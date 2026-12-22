using Cirq.Components.Protoboard;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Cirq.Chat;
using Cirq.UI.Controls;
using Cirq.UI.Services;
using Cirq.Components.Explaining;
using Cirq.Core.Verification;
using Cirq.UI.ViewModels;

namespace Cirq.UI.Views;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer _repaintTimer;
    private CircuitCanvas? _canvas;
    private ProtoboardCanvas? _board;
    private MainWindowViewModel? _viewModel;

    public MainWindow()
    {
        InitializeComponent();

        // The canvas shows live state (LED brightness, logic levels, probe readouts), so it is
        // repainted on a timer rather than only when the user interacts with it.
        _repaintTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(50),
        };
        _repaintTimer.Tick += (_, _) => RefreshLiveState();
        _repaintTimer.Start();

        DataContextChanged += OnDataContextChanged;
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel) return;

        _viewModel = viewModel;
        _canvas = this.FindControl<CircuitCanvas>("Canvas");
        _board = this.FindControl<ProtoboardCanvas>("Board");

        // The view model asks for files through this rather than reaching for a window itself.
        viewModel.FileDialogs = new StorageProviderFileDialogs(this);

        // The scope's plot lives in its panel, so the export is given a way to reach it.
        viewModel.ScopeSource = this.FindControl<ScopePanel>("Scope");

        WireUpCanvas(viewModel);
        WireUpMenu(viewModel);

        viewModel.RequestRedraw += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            _canvas?.InvalidateVisual();
            _board?.InvalidateVisual();
        });
        viewModel.RequestZoomToFit += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (viewModel.IsProtoboardView) _board?.RequestFit();
            else _canvas?.RequestFit();
        });
        viewModel.RequestZoomBy += (_, factor) => Dispatcher.UIThread.Post(() =>
        {
            if (viewModel.IsProtoboardView) _board?.ZoomBy(factor);
            else _canvas?.ZoomBy(factor);
        });
        WireUpBoard(viewModel);

        // Posted rather than called straight: Ctrl+F may have just opened the palette, and the
        // box cannot take focus until the layout that reveals it has run.
        viewModel.FocusPaletteSearchRequested += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            var box = this.FindControl<TextBox>("PaletteSearchBox");

            box?.Focus();
            box?.SelectAll();
        });

        viewModel.RequestNewWindow += (_, _) => OpenAnother(viewModel.Clipboard);

        WireUpAgents(viewModel);

        Dispatcher.UIThread.Post(async () =>
        {
            _canvas?.RequestFit();
            _canvas?.Focus();

            // Asked once the window is up rather than during construction, so the prompt has a
            // parent to be modal to — and before the timer starts, so answering it does not race
            // the first snapshot.
            await viewModel.OfferRecoveryAsync();

            if (_first) await OfferOtherWindowsRecoveryAsync();

            viewModel.StartAutosave();
        });
    }

    /// <summary>
    /// True for the window the application opened with. Only that one goes looking for snapshots
    /// belonging to windows that are not there any more — a window opened later has not lost
    /// anything, and asking it to offer somebody else's work would be strange.
    /// <para>
    /// Counted rather than passed in. It was a constructor argument first, and the one call site
    /// that had to pass it lost the argument in an unrelated revert — leaving the flag false
    /// everywhere and the recovery it guards silently dead, with nothing to notice it. A window
    /// can work out which one it is without being told.
    /// </para>
    /// </summary>
    private readonly bool _first = System.Threading.Interlocked.Increment(ref _opened) == 1;

    private static int _opened;

    /// <summary>
    /// Another editor, with its own circuit, simulation, scope and history — and the clipboard
    /// of the window it was opened from, so a block can be carried between them.
    /// </summary>
    private static void OpenAnother(Services.ComponentClipboard clipboard)
    {
        new MainWindow { DataContext = new MainWindowViewModel(clipboard) }.Show();
    }

    /// <summary>
    /// Offers back whatever other windows were working on when the application last stopped.
    /// <para>
    /// One window per snapshot, which is what was on screen before — recovering two circuits into
    /// one window would mean choosing which of them to throw away.
    /// </para>
    /// </summary>
    private async Task OfferOtherWindowsRecoveryAsync()
    {
        // This window has already dealt with its own.
        var mine = _viewModel?.Autosave.Location;

        foreach (var store in AutosaveStore.Abandoned())
        {
            if (string.Equals(store.Location, mine, StringComparison.Ordinal)) continue;

            var recovered = new MainWindowViewModel(_viewModel?.Clipboard) { Autosave = store };
            var window = new MainWindow { DataContext = recovered };

            window.Show();

            await recovered.OfferRecoveryAsync();

            recovered.StartAutosave();
        }
    }

    /// <summary>The protoboard view: its moves are undo steps like the schematic's, and it says what's under the pointer.</summary>
    private void WireUpBoard(MainWindowViewModel viewModel)
    {
        if (_board is null) return;

        _board.StatusChanged += (_, message) => viewModel.StatusMessage = message;
        _board.InteractiveEditBegan += (_, label) => viewModel.BeginInteractiveEdit(label);
        _board.InteractiveEditEnded += (_, _) => viewModel.EndInteractiveEdit();
        _board.BoardEdited += (_, _) => viewModel.MarkModified();
        _board.VoltageAt = terminal => viewModel.Simulation.VoltageAt(terminal);
        _board.CurrentInto = terminal => viewModel.Simulation.CurrentInto(terminal);
        _board.IsRunning = () => viewModel.Simulation.IsRunning;
        _board.BenchProbe += (_, probe) => viewModel.SetBenchProbe(probe.Label, probe.Kind, probe.Terminal);
        _board.BuildLessonHole += (_, hole) => viewModel.BuildLessonHole(hole);
        _board.MeterProbed += (_, reading) => viewModel.BuildLessonReading(reading.Red, reading.Volts);
        _board.BenchLeadMoved += (_, move) => viewModel.MoveBenchLead(move.Lead, move.To);
        _board.LayoutChanged += (_, _) => viewModel.SetBuildSteps(_board.BuildSteps);
        viewModel.RequestBuildSheet += async (_, _) => await SaveBuildSheetAsync();
        WireUpLessons(viewModel);
        viewModel.RequestFirmwareDebugger += (_, chip) =>
            new FirmwareDebuggerWindow(new FirmwareDebuggerViewModel(viewModel, chip)).Show(this);
        viewModel.RequestMessage += async (_, report) =>
        {
            if (viewModel.FileDialogs is { } dialogs) await dialogs.ReportAsync(report.Title, report.Text);
        };
        viewModel.RequestArrangeProtoboard += (_, _) => _board.ArrangeAutomatically();
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainWindowViewModel.BuildGuideStep) && viewModel.IsBuildGuideOpen && viewModel.BuildSteps.Count == 0)
                viewModel.SetBuildSteps(_board.BuildSteps);
            if (e.PropertyName == nameof(MainWindowViewModel.IsMeterShown)) Dispatcher.UIThread.Post(() => _board.RequestFit());
            if (e.PropertyName != nameof(MainWindowViewModel.IsProtoboardView)) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (viewModel.IsProtoboardView)
                {
                    _board.RequestFit();
                    _board.Focus();
                    if (_board.Layout is { } layout) viewModel.StatusMessage = ProtoboardCanvas.Summary(layout);
                }
                else
                {
                    _canvas?.Focus();
                }
            });
        };
    }

    /// <summary>
    /// Fault finding's lessons in the Simulate menu, each with its best score, kept in the settings; and Coach Me, which
    /// opens the AI Chat and asks Claude to guide the person to the fault.
    /// </summary>
    private void WireUpLessons(MainWindowViewModel viewModel)
    {
        if (Application.Current is App app)
        {
            viewModel.FaultScores = app.Settings.FaultScores;
            viewModel.SaveSettings = () => app.SettingsStore.Save(app.Settings);
        }

        if (this.FindControl<MenuItem>("LessonsMenu") is { } menu)
        {
            void Fill()
            {
                menu.Items.Clear();
                foreach (var lesson in FaultLessons.All)
                {
                    var item = new MenuItem { Header = viewModel.LessonHeader(lesson), Command = viewModel.StartLessonCommand, CommandParameter = lesson };
                    ToolTip.SetTip(item, lesson.Symptom);
                    menu.Items.Add(item);
                }
            }

            Fill();
            menu.SubmenuOpened += (_, _) => Fill();
        }

        if (this.FindControl<MenuItem>("BuildLessonsMenu") is { } builds)
        {
            void FillBuilds()
            {
                builds.Items.Clear();
                foreach (var lesson in BuildLessons.All)
                {
                    var item = new MenuItem { Header = viewModel.BuildLessonHeader(lesson), Command = viewModel.StartBuildLessonCommand, CommandParameter = lesson };
                    ToolTip.SetTip(item, lesson.Intro);
                    builds.Items.Add(item);
                }
            }

            FillBuilds();
            builds.SubmenuOpened += (_, _) => FillBuilds();
        }

        viewModel.RequestCoach += (_, prompt) =>
        {
            viewModel.IsChatOpen = true;
            Dispatcher.UIThread.Post(() =>
            {
                if (_chat is null) return;
                _chat.Input.Text = prompt;
                _chat.Send();
            });
        };
    }

    /// <summary>The build guide as a page to print: the board's picture, the parts, and every step.</summary>
    private async Task SaveBuildSheetAsync()
    {
        if (_viewModel is null || _board?.Layout is not { } layout || _viewModel.FileDialogs is not { } dialogs) return;
        var title = _viewModel.Circuit.Title.Length > 0 ? _viewModel.Circuit.Title : "circuit";
        var path = await dialogs.PickSavePathAsync($"{title} build sheet.html");
        if (path is null) return;
        if (!path.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) path = Path.ChangeExtension(path, ".html");

        try
        {
            BuildSheet.Write(path, title, _viewModel.Circuit, layout, BuildGuide.Steps(layout));
            _viewModel.StatusMessage = $"Build sheet written to {Path.GetFileName(path)}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            await dialogs.ReportAsync("Build sheet", $"Could not write the build sheet: {ex.Message}");
        }
    }

    private void WireUpCanvas(MainWindowViewModel viewModel)
    {
        if (_canvas is null) return;

        _canvas.TopologyChanged += (_, _) => viewModel.Simulation.InvalidateTopology();
        _canvas.InteractiveEditBegan += (_, label) => viewModel.BeginInteractiveEdit(label);
        _canvas.InteractiveEditEnded += (_, _) => viewModel.EndInteractiveEdit();
        _canvas.ProbeRequested += (_, terminal) => viewModel.AttachProbe(terminal);
        _canvas.ProbeReferenceRequested += (_, terminal) => viewModel.SetProbeReference(terminal);
        _canvas.StatusChanged += (_, message) => viewModel.StatusMessage = message;

        // Following a net label to the page its net continues on: change page first, then go to the
        // label there, which selects it and brings it into view.
        _canvas.RequestSheet += (_, jump) =>
        {
            viewModel.ShowSheetCommand.Execute(jump.Sheet);
            viewModel.GoTo(jump.Target);
        };
    }

    /// <summary>
    /// Connects the menu commands that need the canvas. The view model raises these rather than
    /// holding a reference to a control.
    /// </summary>
    private void WireUpMenu(MainWindowViewModel viewModel)
    {
        viewModel.RequestRotateSelection += (_, _) => _canvas?.RotateSelection();
        viewModel.RequestDeleteSelection += (_, _) => _canvas?.DeleteSelection();
        viewModel.RequestSelect += (_, components) => _canvas?.BringIntoView(components);
        viewModel.RequestClose += (_, _) => Close();
        viewModel.RequestSettings += async (_, _) => await ShowSettingsAsync();
        viewModel.RequestPrint += async (_, _) => await PrintAsync();
        viewModel.RequestAbout += async (_, _) => await ShowAboutAsync();
        viewModel.RequestFrequencyResponse += async (_, _) => await ShowFrequencyResponseAsync();
        viewModel.RequestDcSweep += async (_, _) => await ShowDcSweepAsync();
        viewModel.RequestTransientStep += async (_, _) => await ShowTransientStepAsync();
        viewModel.RequestNoise += async (_, _) => await ShowNoiseAsync();
        viewModel.RequestStability += async (_, _) => await ShowStabilityAsync();
        viewModel.RequestFind += async (_, _) => await ShowFindAsync();
        viewModel.RequestCompare += async (_, _) => await ShowCompareAsync();
        viewModel.RequestExplain += async (_, _) => await ShowExplainAsync();
        viewModel.RequestReport += async (_, _) => await WriteReportAsync();
        viewModel.RequestGoTo += (_, component) => _canvas?.CentreOn(component);
        viewModel.RequestImpedance += async (_, _) => await ShowImpedanceAsync();
        viewModel.RequestPoleZero += async (_, _) => await ShowPoleZeroAsync();
        viewModel.RequestSpecs += async (_, _) => await ShowSpecsAsync();
        viewModel.RequestSymbol += async (_, block) => await ShowSymbolAsync(block);
        viewModel.RequestBus += async (_, _) => await ShowBusAsync();
        viewModel.RequestBlock += async (_, block) => await ShowBlockAsync(block);
        viewModel.RequestSpecSweep += async (_, _) => await ShowSpecSweepAsync();
        viewModel.RequestRuleCheck += async (_, _) => await ShowRuleCheckAsync();
        viewModel.RequestRatings += async (_, _) => await ShowRatingsAsync();
        viewModel.RequestBaseline += async (_, _) => await ShowBaselineAsync();
        viewModel.RequestParameters += async (_, _) => await ShowParametersAsync();
        viewModel.RequestSpectrum += async (_, _) => await ShowSpectrumAsync();
        viewModel.RequestBusDecode += async (_, _) => await ShowBusDecodeAsync();
        viewModel.RequestMonteCarlo += async (_, _) => await ShowMonteCarloAsync();
        viewModel.RequestConditions += async (_, _) => await ShowConditionsAsync();
        viewModel.RequestBlockLibrary += async (_, _) => await ShowBlockLibraryAsync();
        viewModel.RequestSpiceImport += async (_, _) => await ShowSpiceImportAsync();
        viewModel.RequestExamples += async (_, _) => await ShowExamplesAsync();

        // Code-drawn surfaces cannot bind to a resource, so they are told to repaint.
        ThemeManager.ThemeChanged += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            Rendering.CanvasTheme.Invalidate();
            _canvas?.InvalidateVisual();
            _board?.InvalidateVisual();
        });

        // Reflect the controller's starting speed in the Simulate menu.
        viewModel.RefreshSpeedSelection();
        viewModel.Simulation.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(viewModel.Simulation.SpeedFactor)
                or nameof(viewModel.Simulation.IsMaximumThroughput))
            {
                Dispatcher.UIThread.Post(viewModel.RefreshSpeedSelection);
            }
        };
    }

    private async Task ShowAboutAsync()
    {
        var dialog = new AboutWindow { DataContext = new AboutViewModel() };
        await dialog.ShowModal(this);
    }

    private async Task ShowExamplesAsync()
    {
        if (_viewModel is null) return;

        var browser = new ExampleBrowserViewModel();
        var dialog = new ExampleBrowserWindow { DataContext = browser };

        await dialog.ShowModal(this);

        if (browser.Chosen is { } example) _viewModel.LoadExampleCommand.Execute(example);
    }

    private async Task ShowFrequencyResponseAsync()
    {
        if (_viewModel is null) return;

        var dialog = new FrequencyResponseWindow
        {
            DataContext = new FrequencyResponseViewModel(_viewModel.Circuit),
        };

        await dialog.ShowModal(this);
    }

    private async Task ShowDcSweepAsync()
    {
        if (_viewModel is null) return;

        var dialog = new DcSweepWindow
        {
            DataContext = new DcSweepViewModel(_viewModel.Circuit),
        };

        await dialog.ShowModal(this);
    }

    private async Task ShowTransientStepAsync()
    {
        if (_viewModel is null) return;

        var dialog = new TransientStepWindow
        {
            DataContext = new TransientStepViewModel(_viewModel.Circuit),
        };

        await dialog.ShowModal(this);
    }

    private async Task ShowNoiseAsync()
    {
        if (_viewModel is null) return;

        var dialog = new NoiseWindow
        {
            DataContext = new NoiseViewModel(_viewModel.Circuit),
        };

        await dialog.ShowModal(this);
    }

    private async Task ShowStabilityAsync()
    {
        if (_viewModel is null) return;

        var dialog = new StabilityWindow
        {
            DataContext = new StabilityViewModel(_viewModel.Circuit),
        };

        await dialog.ShowModal(this);
    }

    private async Task WriteReportAsync()
    {
        if (_viewModel is null || _viewModel.FileDialogs is not { } dialogs) return;

        var suggested = (_viewModel.Circuit.Title.Length > 0 ? _viewModel.Circuit.Title : "circuit")
                        + " report.html";

        var path = await dialogs.PickSavePathAsync(suggested);
        if (path is null) return;

        if (!path.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            path = Path.ChangeExtension(path, ".html");

        try
        {
            var report = new ReportContent(
                _viewModel.Circuit.Title.Length > 0 ? _viewModel.Circuit.Title : "Circuit",
                Notes: string.Empty,
                Schematic: SchematicSvg(_viewModel.Circuit, _viewModel.CurrentSheet),
                Specs: SpecCheck.EvaluateAllFrom(
                    _viewModel.Circuit.Specs, SpecsViewModel.Samples(_viewModel.Circuit)),
                Explanations: CircuitExplainer.Explain(_viewModel.Circuit));

            DesignReport.Write(_viewModel.Circuit, report, path);

            _viewModel.StatusMessage = $"Report written to {Path.GetFileName(path)}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await dialogs.ReportAsync("Design report", $"Could not write the report: {ex.Message}");
        }
    }

    /// <summary>
    /// The schematic as SVG, through the ordinary exporter so the drawing in a report is the same
    /// drawing an export produces — and a temporary file, because that is the exporter's door.
    /// </summary>
    private static string? SchematicSvg(Cirq.Core.Topology.Circuit circuit, string? sheet)
    {
        var temporary = Path.Combine(Path.GetTempPath(), $"cirq-report-{Guid.NewGuid():N}.svg");

        try
        {
            CircuitExporter.Export(
                circuit, null, temporary,
                new ExportOptions(ExportFormat.Svg, ExportContent.Schematic, Sheet: sheet));

            var svg = File.ReadAllText(temporary);

            // Only the drawing: an SVG file's declaration and doctype have no business inside a
            // page that already has its own.
            var start = svg.IndexOf("<svg", StringComparison.OrdinalIgnoreCase);

            return start < 0 ? null : svg[start..];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or InvalidOperationException)
        {
            // A report without a picture is still a report.
            return null;
        }
        finally
        {
            try
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            catch (IOException)
            {
                // A stray temporary file is not worth failing a report over.
            }
        }
    }

    private async Task ShowExplainAsync()
    {
        if (_viewModel is null) return;

        var model = new ExplainViewModel(_viewModel.Circuit);

        model.RequestHighlight += (_, parts) =>
        {
            _canvas?.SetSelection(parts);

            if (parts.Count > 0) _canvas?.CentreOn(parts[0]);
        };

        await new ExplainWindow { DataContext = model }.ShowModal(this);
    }

    private async Task ShowCompareAsync()
    {
        if (_viewModel is null) return;

        if (_viewModel.FileDialogs is not { } dialogs) return;

        var path = await dialogs.PickOpenPathAsync();
        if (path is null) return;

        var model = CompareViewModel.Build(_viewModel.Circuit, path, out var problem);

        if (model is null)
        {
            await dialogs.ReportAsync("Compare", problem ?? "That file could not be read.");
            return;
        }

        // A file that did not load cleanly can look as though parts were deleted. Say so before
        // showing a list that would otherwise be read as a list of edits.
        if (problem is not null) await dialogs.ReportAsync("Compare", problem);

        await new CompareWindow { DataContext = model }.ShowModal(this);
    }

    private async Task ShowFindAsync()
    {
        if (_viewModel is null) return;

        var model = new FindViewModel(_viewModel.Circuit);

        // A bulk change edits the document and moves values the canvas and inspector are showing.
        model.Changed += (_, _) =>
        {
            _viewModel.MarkModified();
            _viewModel.Inspector.Refresh();
            _viewModel.Simulation.InvalidateTopology();
            RefreshLiveState();
        };

        model.RequestGoTo += (_, component) => _viewModel.GoTo(component);

        await new FindWindow { DataContext = model }.ShowModal(this);
    }

    private async Task ShowImpedanceAsync()
    {
        if (_viewModel is null) return;

        var dialog = new ImpedanceWindow
        {
            DataContext = new ImpedanceViewModel(_viewModel.Circuit),
        };

        await dialog.ShowModal(this);
    }

    private async Task ShowPoleZeroAsync()
    {
        if (_viewModel is null) return;

        var dialog = new PoleZeroWindow
        {
            DataContext = new PoleZeroViewModel(_viewModel.Circuit),
        };

        await dialog.ShowModal(this);
    }

    /// <summary>
    /// Draws a block's symbol: its shape, and where its pins go. Nothing here changes what the
    /// block does — a pin that moves keeps its identity and everything wired to it stays wired.
    /// </summary>
    private async Task ShowSymbolAsync(Cirq.Components.Hierarchy.Subcircuit block)
    {
        if (_viewModel is null) return;

        var model = new SymbolViewModel(block);

        model.Changed += (_, _) =>
        {
            _viewModel.MarkModified();
            _canvas?.InvalidateVisual();
        };

        await new SymbolWindow { DataContext = model }.ShowModal(this);

        _canvas?.InvalidateVisual();
    }

    /// <summary>
    /// Puts a bus on the drawing: a column of numbered taps, and the line beside them. They land in
    /// the middle of the view rather than at the origin, which is where somebody is looking.
    /// </summary>
    private async Task ShowBusAsync()
    {
        if (_viewModel is null || _canvas is null) return;

        var centre = _canvas.ScreenToWorld(
            new Avalonia.Point(_canvas.Bounds.Width / 2, _canvas.Bounds.Height / 2));

        var model = new BusViewModel(_viewModel.Circuit)
        {
            X = Math.Round(centre.X / 10) * 10,
            Y = Math.Round(centre.Y / 10) * 10,
        };

        model.Added += (_, _) =>
        {
            _viewModel.Simulation.InvalidateTopology();
            _viewModel.MarkModified();
            _canvas.BringIntoView(model.Placed);
        };

        await new BusWindow { DataContext = model }.ShowModal(this);
    }

    /// <summary>
    /// What is inside a block: its parts drawn by the ordinary canvas, with the probe tool reaching
    /// in. A probe attached in there goes on this circuit, so it appears on this window's scope.
    /// </summary>
    private async Task ShowBlockAsync(Cirq.Components.Hierarchy.Subcircuit block)
    {
        if (_viewModel is null) return;

        var model = new BlockViewModel(block, _viewModel.Circuit);

        model.ProbesChanged += (_, _) =>
        {
            _viewModel.Simulation.Simulator?.ResolveProbes();
            _viewModel.MarkModified();
        };

        model.Changed += (_, _) =>
        {
            _viewModel.Simulation.InvalidateTopology();
            _viewModel.MarkModified();
        };

        var dialog = new BlockWindow { DataContext = model };

        await dialog.ShowModal(this);

        _canvas?.InvalidateVisual();
    }

    /// <summary>
    /// The requirements across a range rather than at one point — which is what a design is signed
    /// off against.
    /// </summary>
    private async Task ShowSpecSweepAsync()
    {
        if (_viewModel is null) return;

        var dialog = new SpecSweepWindow { DataContext = new SpecSweepViewModel(_viewModel.Circuit) };

        await dialog.ShowModal(this);
    }

    private async Task ShowSpecsAsync()
    {
        if (_viewModel is null) return;

        var model = new SpecsViewModel(_viewModel.Circuit);

        // Adding or editing a requirement changes the document, the same as moving a part does.
        model.Changed += (_, _) => _viewModel.MarkModified();

        var dialog = new SpecsWindow { DataContext = model };

        await dialog.ShowModal(this);
    }

    private async Task ShowSpectrumAsync()
    {
        if (_viewModel is null) return;

        var dialog = new SpectrumAnalyserWindow
        {
            DataContext = new SpectrumViewModel(_viewModel.Circuit),
        };

        await dialog.ShowModal(this);
    }

    private async Task ShowSpiceImportAsync()
    {
        if (_viewModel is null) return;

        var dialog = new SpiceImportWindow
        {
            DataContext = new SpiceImportViewModel(
                _viewModel.UserModels, _viewModel.Circuit, _viewModel.Blocks),
        };

        await dialog.ShowModal(this);
    }

    private async Task ShowBlockLibraryAsync()
    {
        if (_viewModel is null) return;

        var dialog = new BlockLibraryWindow
        {
            DataContext = new BlockLibraryViewModel(_viewModel),
        };

        await dialog.ShowModal(this);
    }

    private async Task ShowConditionsAsync()
    {
        if (_viewModel is null) return;

        var model = new ConditionsViewModel(_viewModel.Circuit);

        // Temperature is baked into the engine when it is built, so a change is a rebuild rather
        // than something the next time point picks up.
        model.Changed += (_, _) => _viewModel.OnConditionsChanged();

        var dialog = new ConditionsWindow { DataContext = model };

        await dialog.ShowModal(this);
    }

    private async Task ShowMonteCarloAsync()
    {
        if (_viewModel is null) return;

        var dialog = new MonteCarloWindow
        {
            DataContext = new MonteCarloViewModel(_viewModel.Circuit),
        };

        await dialog.ShowModal(this);
    }

    private async Task ShowBusDecodeAsync()
    {
        if (_viewModel is null) return;

        var dialog = new BusDecodeWindow
        {
            DataContext = new BusDecodeViewModel(_viewModel.Circuit),
        };

        await dialog.ShowModal(this);
    }

    private async Task ShowRuleCheckAsync()
    {
        if (_viewModel is null) return;

        var model = new RuleCheckViewModel(_viewModel.Circuit);

        // Revealing a part has to reach the canvas behind the dialog, so the selection is made
        // and repainted while the window is still open — which is the point: read the finding,
        // press the button, see which part it means.
        model.RevealRequested += (_, components) => _viewModel.Reveal(components);

        var dialog = new RuleCheckWindow { DataContext = model };

        await dialog.ShowModal(this);
    }

    private async Task ShowParametersAsync()
    {
        if (_viewModel is null) return;

        var model = new ParametersViewModel(_viewModel.Circuit);

        // A parameter change rewrites part values, so the document is edited and the canvas and
        // the inspector are both looking at numbers that have moved underneath them.
        model.Changed += (_, _) =>
        {
            _viewModel.MarkModified();
            _viewModel.Inspector.Refresh();
            RefreshLiveState();
        };

        var dialog = new ParametersWindow { DataContext = model };

        await dialog.ShowModal(this);

        _viewModel.Simulation.InvalidateTopology();
    }

    private async Task ShowBaselineAsync()
    {
        if (_viewModel is null) return;

        var model = new BaselineViewModel(_viewModel.Circuit);

        // Taking or forgetting a baseline edits the document, and a document that changed without
        // being marked changed is a document somebody closes without being asked.
        model.Changed += (_, _) => _viewModel.MarkModified();

        var dialog = new BaselineWindow { DataContext = model };

        await dialog.ShowModal(this);
    }

    private async Task ShowRatingsAsync()
    {
        if (_viewModel is null) return;

        var dialog = new RatingsWindow
        {
            DataContext = new RatingsViewModel(_viewModel.Simulation),
        };

        await dialog.ShowModal(this);

        // Averaging runs the circuit forward, so the canvas and the scope are looking at a
        // different moment from the one they were. Repainting is the difference between that being
        // obvious and it looking like the window broke something.
        RefreshLiveState();
    }

    /// <summary>
    /// The print dialog, and what follows from it: a page-sized PDF written to a temporary file
    /// and handed to whatever this system prints with.
    /// </summary>
    private async Task PrintAsync()
    {
        if (_viewModel is null) return;

        var scope = this.FindControl<ScopePanel>("Scope");

        var model = new PrintViewModel(
            scope?.HasTraces == true, PrintService.CanSpoolDirectly(), _viewModel.Circuit)
        {
            IncludeTraces = false,
        };

        var dialog = new PrintWindow { DataContext = model };

        if (await dialog.ShowDialog<bool>(this) != true) return;

        try
        {
            // Named after the circuit rather than given a random name: whichever route it takes,
            // somebody ends up looking at this file in a viewer or a print queue.
            var stem = string.IsNullOrWhiteSpace(_viewModel.Circuit.Title)
                ? "circuit"
                : string.Concat(_viewModel.Circuit.Title.Split(Path.GetInvalidFileNameChars()));

            var path = Path.Combine(Path.GetTempPath(), $"{stem}.pdf");

            CircuitExporter.WritePrintable(
                _viewModel.Circuit,
                model.IncludeTraces ? scope : null,
                path,
                new ExportOptions(
                    ExportFormat.Pdf,
                    model.Content,
                    IncludePartsList: model.IncludePartsList,
                    Live: _viewModel.ShowLiveValues ? _viewModel.Readings() : null,
                    Sheet: _viewModel.CurrentSheet,
                    // Paper gets the whole document: a printed schematic missing two of its three
                    // pages is not a printed schematic.
                    AllSheets: true),
                model.Setup);

            _viewModel.StatusMessage = PrintService.Send(path).Message;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException
                                      or UnauthorizedAccessException)
        {
            _viewModel.StatusMessage = $"Could not print: {ex.Message}";
        }
    }

    private async Task ShowSettingsAsync()
    {
        if (Application.Current is not App app) return;

        var dialog = new SettingsWindow
        {
            DataContext = new SettingsViewModel(app.SettingsStore, app.Settings),
        };

        await dialog.ShowModal(this);
    }

    private void RefreshLiveState()
    {
        if (_viewModel is null) return;

        if (_viewModel.ShowCurrentFlow && _canvas is not null)
        {
            // Nothing is stepping while it is paused, so the snapshot has to be asked for.
            if (!_viewModel.Simulation.IsRunning) _viewModel.Simulation.RefreshWireCurrents();

            _canvas.WireCurrents = _viewModel.Simulation.WireCurrents;
        }
        else if (_canvas is not null)
        {
            _canvas.WireCurrents = null;
        }

        // Read whenever anything could show them: the annotation on the drawing, or the hover card,
        // which carries them even with the annotation off. Both off and nothing is worked out.
        var wantsReadings = _viewModel.ShowLiveValues || _viewModel.ShowHoverDetails;

        _viewModel.Simulation.TrackLiveValues = wantsReadings;

        if (wantsReadings && _canvas is not null)
        {
            if (!_viewModel.Simulation.IsRunning) _viewModel.Simulation.RefreshLiveValues();

            _canvas.LiveValues = _viewModel.Simulation.LiveValues;
        }
        else if (_canvas is not null)
        {
            _canvas.LiveValues = null;
        }

        _canvas?.InvalidateVisual();
        if (_board is { IsVisible: true }) _board.InvalidateVisual();

        // The parts can be worked from the canvas too — double-clicking a switch still flips it —
        // so the panel follows the components rather than assuming it is the only thing moving them.
        _viewModel.ControlPanel.Refresh();

        var simTime = this.FindControl<TextBlock>("SimTimeLabel");
        if (simTime is not null)
            simTime.Text = $"t = {Cirq.Core.Units.SiPrefix.Format(_viewModel.Simulation.SimulationTime, "s")}";

        var rate = this.FindControl<TextBlock>("RateLabel");
        if (rate is not null)
            rate.Text = _viewModel.Simulation.IsRunning
                ? $"{_viewModel.Simulation.StepsPerSecond / 1000.0:0.#}k steps/s"
                : string.Empty;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyModifiers == KeyModifiers.Control)
        {
            switch (e.Key)
            {
                case Key.O:
                    _viewModel?.OpenCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.S:
                    _viewModel?.SaveCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.N:
                    _viewModel?.NewCircuitCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.Z:
                    _viewModel?.UndoCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.Y:
                    _viewModel?.RedoCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.E:
                    _viewModel?.ExportCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.C:
                    _viewModel?.CopySelectionCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.V:
                    _viewModel?.PasteCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.F:
                    _viewModel?.FocusPaletteSearchCommand.Execute(null);
                    e.Handled = true;
                    return;
            }
        }

        // Zoom, on every spelling of plus and minus a keyboard offers. The unshifted key is
        // OemPlus on most layouts, the numeric keypad reports Add and Subtract, and typing an
        // actual "+" means holding shift as well — so all of them count rather than only the one
        // the menu has room to print.
        if (e.KeyModifiers is KeyModifiers.Control or (KeyModifiers.Control | KeyModifiers.Shift))
        {
            switch (e.Key)
            {
                // Sheets, on a drawing split into pages. Ctrl-held because PageDown on its own
                // belongs to whatever list has the focus.
                case Key.PageDown:
                    _viewModel?.NextSheetCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.PageUp:
                    _viewModel?.PreviousSheetCommand.Execute(null);
                    e.Handled = true;
                    return;

                case Key.OemPlus or Key.Add:
                    _viewModel?.ZoomInCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.OemMinus or Key.Subtract:
                    _viewModel?.ZoomOutCommand.Execute(null);
                    e.Handled = true;
                    return;
            }
        }

        if (e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && e.Key == Key.S)
        {
            _viewModel?.SaveAsCommand.Execute(null);
            e.Handled = true;
            return;
        }

        // Ctrl+Shift+Z redoes as well, which is what the rest of the world does and what anyone
        // who has not found Ctrl+Y will try.
        if (e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && e.Key == Key.Z)
        {
            _viewModel?.RedoCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers == KeyModifiers.None)
        {
            switch (e.Key)
            {
                // Transport shortcuts work wherever focus sits. Space is deliberately not one of
                // them: on the canvas it is the pan modifier.
                case Key.F5:
                    _viewModel?.PlayPauseCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.F6:
                    _viewModel?.StepCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.F8:
                    _viewModel?.ResetSimulationCommand.Execute(null);
                    e.Handled = true;
                    return;

                // Panel collapse, so the canvas can be given the whole window without reaching
                // for the mouse.
                case Key.F9:
                    _viewModel?.TogglePaletteCommand.Execute(null);
                    e.Handled = true;
                    return;
                case Key.F10:
                    _viewModel?.ToggleInspectorCommand.Execute(null);
                    e.Handled = true;
                    return;

                // The protoboard view, in place of the schematic.
                case Key.F11:
                    _viewModel?.ToggleProtoboardCommand.Execute(null);
                    e.Handled = true;
                    return;

                // The AI Chat, beside the properties panel.
                case Key.F12:
                    _viewModel?.ToggleChatCommand.Execute(null);
                    e.Handled = true;
                    return;
            }
        }

        base.OnKeyDown(e);
    }

    // ---- AI chat and agents ----------------------------------------------

    private ChatPanel? _chat;
    private LazyToolBridge? _chatTools;

    /// <summary>
    /// The folder the AI Chat's file paths start from and stay inside: the Documents folder, or the home folder where
    /// there is none.
    /// </summary>
    internal string ChatRoot { get; set; } =
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) is { Length: > 0 } docs && Directory.Exists(docs)
            ? docs
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>This window's AI Chat panel, made the first time it is opened (null until then).</summary>
    internal ChatPanel? Chat => _chat;

    private void WireUpAgents(MainWindowViewModel viewModel)
    {
        if (Application.Current is not App app) return;

        viewModel.AllowAgents = app.Settings.AllowAgents;
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainWindowViewModel.AllowAgents) && viewModel.AllowAgents != app.Settings.AllowAgents)
                viewModel.StatusMessage = app.SetAllowAgents(viewModel.AllowAgents);
            else if (e.PropertyName == nameof(MainWindowViewModel.IsChatOpen) && viewModel.IsChatOpen)
                OpenChat(app, viewModel);
        };
        viewModel.RequestConnectAgent += async (_, _) => await ShowConnectAgentAsync(app);

        // Outside agents work in the window used last.
        app.Agents.Opened(viewModel, this);
        app.Agents.Activated(viewModel);
        Activated += (_, _) => app.Agents.Activated(viewModel);
        Closed += async (_, _) =>
        {
            app.Agents.Closed(viewModel);
            _chat?.Stop();
            if (_chatTools is not null) await _chatTools.DisposeAsync();
        };
    }

    /// <summary>Shows the chat, making it on first use: its conversation and the in-process MCP server it works through.</summary>
    private void OpenChat(App app, MainWindowViewModel viewModel)
    {
        if (_chat is null)
        {
            _chatTools = new LazyToolBridge(async cancel => await McpToolBridge.StartAsync(app.Agents.ChatHost(viewModel, ChatRoot), cancel));
            var folder = Path.GetDirectoryName(app.SettingsStore.Location) ?? Path.GetTempPath();
            _chat = new ChatPanel(_chatTools, ApiKeyStore.ForApp(folder), text => viewModel.StatusMessage = text, app.Settings, ApiKeyStore.ForServer(folder))
            {
                SaveSettings = () => app.SettingsStore.Save(app.Settings),
            };
            _chat.Ledger = app.ChatUsage;
            _chat.History = new ChatHistory(Path.Combine(folder, "Chats"));
            _chat.RestoreLast();
            _chat.CloseRequested += () => viewModel.IsChatOpen = false;
            if (this.FindControl<Border>("ChatHost") is { } host) host.Child = _chat;
        }
        _chat.RefreshIntro();
        _chat.FocusInput();
    }

    /// <summary>
    /// The network door's part of Connect an Agent: the switch, where it listens, the working folder, HTTPS, the token
    /// (masked; Copy and New) and how a client on another computer connects. Each change is saved and applied at once.
    /// </summary>
    internal Control NetworkSection(App app)
    {
        var s = app.Settings;
        var panel = new StackPanel { Spacing = 6, Name = "NetworkSection" };
        var allow = new CheckBox
        {
            Name = "AllowNetworkAgents",
            Content = "Allow AI agents on other computers (MCP over the network, with an access token)",
            IsChecked = s.AllowNetworkAgents,
        };
        ToolTip.SetTip(allow, "Any MCP client on your network that has the token can then work in the window you used last, as an agent on this computer can. Plain HTTP unless you give a certificate.");
        var details = new StackPanel { Spacing = 6 };
        var state = new SelectableTextBlock { Name = "NetworkState", TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 12 };
        var token = new TextBlock { Name = "NetworkToken", FontFamily = new Avalonia.Media.FontFamily("monospace"), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        void Show()
        {
            details.IsVisible = allow.IsChecked == true;
            token.Text = Mask(app.NetworkToken);
            var url = app.Agents.NetworkUrls.FirstOrDefault() ?? $"http://<this computer>:{s.NetworkAgentsPort}/mcp";
            state.Text = (app.Agents.NetworkRunning
                    ? "Agents connect to " + string.Join(" or ", app.Agents.NetworkUrls) + " with the header \"Authorization: Bearer <token>\". For Claude Code on the other computer:\n\n"
                    : "Not listening: " + (app.NetworkProblem ?? "opening…") + "\n\nFor Claude Code on the other computer, once it's open:\n\n")
                + $"    claude mcp add --transport http cirqavalonia {url} --header \"Authorization: Bearer <token>\"";
        }
        async Task Apply()
        {
            app.SettingsStore.Save(s);
            var status = await app.SyncNetworkAsync();
            if (status.Length > 0 && DataContext is MainWindowViewModel vm) vm.StatusMessage = status;
            Show();
        }
        TextBox Setting(string name, string value, string placeholder, Action<string> set)
        {
            var box = new TextBox { Name = name, Text = value, PlaceholderText = placeholder };
            var applied = box.Text;
            async Task Changed()
            {
                if (box.Text == applied) return;
                applied = box.Text;
                set(box.Text?.Trim() ?? "");
                await Apply();
            }
            box.LostFocus += async (_, _) => await Changed();
            box.KeyDown += async (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) await Changed(); };
            return box;
        }
        details.Children.Add(Setting("NetworkAddress", s.NetworkAgentsAddress, "Listen on: 0.0.0.0 (every network), localhost, or one of this computer's addresses", v => s.NetworkAgentsAddress = v.Length > 0 ? v : "0.0.0.0"));
        details.Children.Add(Setting("NetworkPort", s.NetworkAgentsPort.ToString(System.Globalization.CultureInfo.InvariantCulture), "Port", v =>
        {
            if (int.TryParse(v, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535) s.NetworkAgentsPort = port;
        }));
        details.Children.Add(Setting("NetworkFolder", s.NetworkAgentsFolder, "Working folder for network agents (Documents if empty)", v => s.NetworkAgentsFolder = v));
        details.Children.Add(Setting("NetworkCertificate", s.NetworkAgentsCertificate, "HTTPS certificate, a PEM file (plain HTTP if empty)", v => s.NetworkAgentsCertificate = v));
        details.Children.Add(Setting("NetworkKey", s.NetworkAgentsKey, "The certificate's private key, a PEM file", v => s.NetworkAgentsKey = v));
        var copy = new Button { Content = "Copy Token" };
        copy.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, app.NetworkToken);
        };
        var renew = new Button { Name = "NewTokenButton", Content = "New Token" };
        ToolTip.SetTip(renew, "Makes a new access token: agents given the old one can no longer connect.");
        renew.Click += async (_, _) =>
        {
            app.RenewNetworkToken();
            await app.SyncNetworkAsync();
            Show();
        };
        details.Children.Add(new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, Children = { new TextBlock { Text = "Access token:", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center }, token, copy, renew } });
        details.Children.Add(state);
        allow.IsCheckedChanged += async (_, _) =>
        {
            s.AllowNetworkAgents = allow.IsChecked == true;
            await Apply();
        };
        Show();
        panel.Children.Add(allow);
        panel.Children.Add(details);
        return panel;
    }

    /// <summary>A token as it's shown: its first and last four characters.</summary>
    internal static string Mask(string token) => token.Length <= 12 ? new string('•', token.Length) : token[..4] + "…" + token[^4..];

    /// <summary>How to give an outside agent (Claude Code, Claude Desktop) CirqAvalonia's tools.</summary>
    private async Task ShowConnectAgentAsync(App app)
    {
        var exe = Environment.ProcessPath ?? "CirqAvalonia";
        var quoted = exe.Contains(' ') ? $"\"{exe}\"" : exe;
        var text = new SelectableTextBlock
        {
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            FontSize = 13,
            Text =
                "CirqAvalonia is an MCP server: an AI agent can build, wire, probe and run circuits with the same parts and analyses you use.\n\n" +
                "To have an agent work in this app, turn on AI › Allow AI Agents (it is " + (app.Settings.AllowAgents ? "on" : "off") + " now), then add the server to the agent. For Claude Code:\n\n" +
                $"    claude mcp add cirqavalonia -- {quoted} --mcp --attach\n\n" +
                "For Claude Desktop, in claude_desktop_config.json under \"mcpServers\":\n\n" +
                $"    \"cirqavalonia\": {{ \"command\": \"{exe.Replace("\\", "\\\\")}\", \"args\": [\"--mcp\", \"--attach\"] }}\n\n" +
                "The agent then works in the window you used last, and you see every change; Ctrl+Z undoes its steps. Without --attach the server works on a circuit of its own with no window, " +
                "and --root FOLDER sets the folder its files are read from and saved to.\n\n" +
                "Or press F12 for the AI Chat, which needs only an Anthropic API key.\n\n" +
                "An agent on another computer can connect over the network instead, once you allow it below: it needs the address and the access token. " +
                "Give the token only to agents you'd let use this computer that way, and use HTTPS on a network you don't trust.",
        };
        var network = NetworkSection(app);
        var close = new Button { Name = "CloseButton", Content = "Close", Width = 90, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center };
        var dialog = new Window
        {
            Icon = Cirq.UI.Services.AppIcon.Window(),
            Title = "Connect an AI Agent",
            Width = 640,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Border { Padding = new Thickness(18), Child = new StackPanel { Spacing = 14, Children = { text, network, close } } },
        };
        dialog.Bind(BackgroundProperty, dialog.GetResourceObservable("PanelBackground"));
        text.Bind(SelectableTextBlock.ForegroundProperty, dialog.GetResourceObservable("TextPrimary"));
        close.Click += (_, _) => dialog.Close();
        await dialog.ShowModal(this);
    }

    // ---- sheet tabs ------------------------------------------------------

    /// <summary>
    /// Goes to the page a tab is for.
    /// <para>
    /// Handled here rather than by a command on the tab, because a tab is a button wrapped round a
    /// label and a text box, and the interesting half of it — the rename — is an interaction rather
    /// than a command anyway.
    /// </para>
    /// </summary>
    private void OnSheetTabClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_viewModel is null) return;
        if (Tab(sender) is not { } tab) return;

        // A click while the name is being typed is a click in the box, not a change of page.
        if (tab.IsEditing) return;

        _viewModel.ShowSheetCommand.Execute(tab.Committed);
    }

    /// <summary>
    /// Starts renaming the page on screen. Only that one: double-clicking another tab is somebody
    /// going to it twice, and putting them into a rename they did not ask for.
    /// </summary>
    private void OnSheetTabDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (Tab(sender) is not { } tab || !tab.IsCurrent) return;

        tab.Committed = tab.Name;
        tab.IsEditing = true;

        // The box only exists once the tab has been told to show it, so the focus waits a beat.
        Dispatcher.UIThread.Post(() =>
        {
            if (sender is not Control control) return;

            if (control.GetVisualDescendants().OfType<TextBox>().FirstOrDefault() is not { } box)
                return;

            box.Focus();
            box.SelectAll();
        });

        e.Handled = true;
    }

    private void OnSheetNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (Tab(sender) is not { } tab) return;

        switch (e.Key)
        {
            case Key.Enter:
                Commit(tab);
                e.Handled = true;
                break;

            case Key.Escape:
                // Back to the name it had, which is the whole point of remembering it.
                tab.Name = tab.Committed;
                tab.IsEditing = false;
                e.Handled = true;
                break;
        }
    }

    private void OnSheetNameCommitted(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Tab(sender) is { IsEditing: true } tab) Commit(tab);
    }

    private void Commit(SheetTabViewModel tab)
    {
        tab.IsEditing = false;

        if (string.Equals(tab.Name, tab.Committed, StringComparison.Ordinal)) return;

        // A name the document will not take — blank, or one another page already has — puts back
        // what it was and says so on the status line, rather than leaving a tab claiming a name
        // that nothing on disk agrees with.
        if (_viewModel?.RenameSheet(tab.Committed, tab.Name) != true) tab.Name = tab.Committed;
    }

    private static SheetTabViewModel? Tab(object? sender) =>
        (sender as Control)?.DataContext as SheetTabViewModel;
}
