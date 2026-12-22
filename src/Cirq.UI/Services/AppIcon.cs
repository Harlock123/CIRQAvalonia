using Avalonia.Controls;
using Avalonia.Platform;

namespace Cirq.UI.Services;

/// <summary>
/// The app's icon for windows built in code (dialogs); a window in XAML sets <c>Icon="/Assets/AppIcon.ico"</c>.
/// Assets/make-icons.sh makes the .ico from AppIcon.svg.
/// </summary>
public static class AppIcon
{
    /// <summary>A fresh icon each time: a <see cref="WindowIcon"/> is cheap, and the asset is in the program.</summary>
    public static WindowIcon Window() => new(AssetLoader.Open(new Uri("avares://Cirq.UI/Assets/AppIcon.ico")));
}
