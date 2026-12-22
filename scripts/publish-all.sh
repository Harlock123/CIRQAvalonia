#!/usr/bin/env bash
#
# Builds CirqAvalonia as a self-contained single-file executable for every supported
# platform, then archives each one ready to attach to a GitHub release.
#
#   ./scripts/publish-all.sh              # version 0.1.0
#   ./scripts/publish-all.sh 1.2.0        # explicit version
#   ./scripts/publish-all.sh 1.2.0 win-x64 linux-x64    # only those targets
#
# Output lands in dist/ : one archive per platform plus SHA256SUMS.
#
# Self-contained means the .NET runtime travels inside the executable, so there is
# nothing for a user to install first. Cross-building every target from one machine
# works because the runtime packs come from NuGet.

set -euo pipefail

VERSION="${1:-0.1.0}"
shift || true

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PROJECT="$ROOT/src/Cirq.UI/Cirq.UI.csproj"
# The command-line tool ships beside the application: it is the same engine with no window, for a
# build machine that has no display. Published separately because it is a separate executable, into
# the same package because somebody who downloads the release should have both.
CLI="$ROOT/src/Cirq.Cli/Cirq.Cli.csproj"
DIST="$ROOT/dist"
STAGE="$DIST/.stage"

ALL_RIDS=(win-x64 win-x86 win-arm64 osx-x64 osx-arm64 linux-x64 linux-arm64)
RIDS=("$@")
[ ${#RIDS[@]} -eq 0 ] && RIDS=("${ALL_RIDS[@]}")

# Friendly names for the release page, so a user does not have to know what a RID is.
describe() {
  case "$1" in
    win-x64)     echo "Windows (64-bit, Intel/AMD)" ;;
    win-x86)     echo "Windows (32-bit)" ;;
    win-arm64)   echo "Windows (ARM64)" ;;
    osx-x64)     echo "macOS (Intel)" ;;
    osx-arm64)   echo "macOS (Apple Silicon)" ;;
    linux-x64)   echo "Linux (64-bit, Intel/AMD)" ;;
    linux-arm64) echo "Linux (ARM64)" ;;
    *)           echo "$1" ;;
  esac
}

rm -rf "$DIST"
mkdir -p "$STAGE"

echo "CirqAvalonia $VERSION — publishing ${#RIDS[@]} target(s)"
echo

failed=()

for rid in "${RIDS[@]}"; do
  printf '  %-12s %s\n' "$rid" "$(describe "$rid")"

  out="$STAGE/$rid"
  log="$STAGE/$rid.log"

  # One self-extracting file: IncludeNativeLibrariesForSelfExtract packs Skia, HarfBuzz and the
  # platform's native libraries inside, and IncludeAllContentForSelfExtract packs everything else
  # too (the SDK warns that it is a legacy mode; it stays, as in the rest of the family).
  #
  # PublishTrimmed is deliberately OFF. The properties inspector and the .cirq
  # serializer both discover component parameters by reflection
  # (ComponentReflection.EditableProperties), so a trimmer would strip properties
  # that nothing appears to reference and break both at runtime rather than at build
  # time. Size is not worth a silent failure.
  #
  # ReadyToRun is also off: it needs a cross-compiler matching the target
  # architecture, which would stop this script running anywhere but the host's own
  # platform. Compression claws back more than R2R costs in download size.
  if ! dotnet publish "$PROJECT" \
      --configuration Release \
      --runtime "$rid" \
      --self-contained true \
      --output "$out" \
      --nologo \
      --verbosity quiet \
      -p:PublishSingleFile=true \
      -p:IncludeNativeLibrariesForSelfExtract=true \
      -p:IncludeAllContentForSelfExtract=true \
      -p:EnableCompressionInSingleFile=true \
      -p:PublishTrimmed=false \
      -p:PublishReadyToRun=false \
      -p:DebugType=none \
      -p:DebugSymbols=false \
      -p:SatelliteResourceLanguages=en \
      -p:Version="$VERSION" \
      -p:InformationalVersion="$VERSION" \
      > "$log" 2>&1; then
    echo "      FAILED — see $log"
    tail -n 12 "$log" | sed 's/^/      /'
    failed+=("$rid")
    continue
  fi

  # Single-file publish still emits the odd loose file; the executable is what ships.
  name="cirqavalonia-$VERSION-$rid"
  pkg="$STAGE/$name"
  mkdir -p "$pkg"

  # Skia and HarfBuzz (and on a Mac Avalonia's own native library) must be packed inside the one
  # file, for the same machine as the program, with nothing left beside it.
  case "$rid" in
    win-*) program=Cirq.UI.exe; libs="libSkiaSharp.dll libHarfBuzzSharp.dll" ;;
    osx-*) program=Cirq.UI;     libs="libSkiaSharp.dylib libHarfBuzzSharp.dylib libAvaloniaNative.dylib" ;;
    *)     program=Cirq.UI;     libs="libSkiaSharp.so libHarfBuzzSharp.so" ;;
  esac
  # shellcheck disable=SC2086
  if ! python3 "$ROOT/tools/check_single_file.py" "$out/$program" $libs > "$STAGE/$rid-check.log" 2>&1; then
    echo "      not one self-contained file:"
    sed 's/^/      /' "$STAGE/$rid-check.log"
    failed+=("$rid")
    continue
  fi

  if [[ "$rid" == win-* ]]; then
    cp "$out/Cirq.UI.exe" "$pkg/CirqAvalonia.exe"
  elif [[ "$rid" == osx-* ]]; then
    # On macOS the editor goes in an app bundle, CirqAvalonia.app, with its icon, so Finder and the
    # Dock show it and it opens without a Terminal window. codesign then seals the whole bundle ad hoc
    # (there's no developer ID), Info.plist and the icon included: an unsealed bundle is one macOS
    # calls "damaged" rather than offering Open Anyway. codesign only exists on a Mac, which is why
    # CI builds the macOS archives on a macOS runner.
    app="$pkg/CirqAvalonia.app"
    bundle_version="${VERSION%%[-+]*}"   # CFBundleVersion is numbers and dots only
    mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
    cp "$out/Cirq.UI" "$app/Contents/MacOS/CirqAvalonia"
    chmod +x "$app/Contents/MacOS/CirqAvalonia"
    cp "$ROOT/src/Cirq.UI/Assets/AppIcon.icns" "$app/Contents/Resources/AppIcon.icns"
    sed "s/__VERSION__/$bundle_version/g" "$ROOT/packaging/macos/Info.plist" > "$app/Contents/Info.plist"
    python3 -c "import plistlib, sys; plistlib.load(open(sys.argv[1], 'rb'))" "$app/Contents/Info.plist"
    if command -v codesign >/dev/null 2>&1; then
      if ! { codesign --force --sign - "$app" && codesign --verify --deep --strict "$app"; } > "$STAGE/$rid-sign.log" 2>&1; then
        echo "      codesign FAILED:"
        sed 's/^/      /' "$STAGE/$rid-sign.log"
        failed+=("$rid")
        continue
      fi
    else
      echo "      (no codesign here: CirqAvalonia.app is unsealed; release builds come from a Mac)"
    fi
  else
    cp "$out/Cirq.UI" "$pkg/CirqAvalonia"
    chmod +x "$pkg/CirqAvalonia"
  fi

  # The command-line tool. Its failure is not the release's failure: a missing cirq is worth
  # saying out loud, and not worth throwing away six working platform builds over.
  cliout="$STAGE/$rid-cli"
  clilog="$STAGE/$rid-cli.log"

  if dotnet publish "$CLI" \
      --configuration Release \
      --runtime "$rid" \
      --self-contained true \
      --output "$cliout" \
      --nologo \
      --verbosity quiet \
      -p:PublishSingleFile=true \
      -p:IncludeNativeLibrariesForSelfExtract=true \
      -p:IncludeAllContentForSelfExtract=true \
      -p:EnableCompressionInSingleFile=true \
      -p:PublishTrimmed=false \
      -p:PublishReadyToRun=false \
      -p:DebugType=none \
      -p:DebugSymbols=false \
      -p:SatelliteResourceLanguages=en \
      -p:Version="$VERSION" \
      -p:InformationalVersion="$VERSION" \
      > "$clilog" 2>&1; then
    if [[ "$rid" == win-* ]]; then
      cp "$cliout/cirq.exe" "$pkg/cirq.exe"
    else
      cp "$cliout/cirq" "$pkg/cirq"
      chmod +x "$pkg/cirq"
    fi
  else
    echo "      cirq (command line) FAILED — see $clilog"
    tail -n 6 "$clilog" | sed 's/^/      /'
  fi

  cp "$ROOT/README.md" "$pkg/"
  cp "$ROOT/docs/USER_GUIDE.md" "$pkg/" 2>/dev/null || true

  if [[ "$rid" == osx-* ]]; then
    # Unsigned builds are quarantined by Gatekeeper on first run; tell the user how
    # to clear it rather than letting them hit "app is damaged" with no explanation.
    cat > "$pkg/MACOS-FIRST-RUN.txt" <<'EOF'
This build is not code-signed or notarized, so macOS quarantines it on download
and Gatekeeper blocks the first launch. You only need to do this once.

Without a terminal:

  1. Double-click CirqAvalonia.app. macOS refuses and offers only Done or Move to
     Bin. Choose Done -- that refusal is what arms the next step.
  2. Open System Settings > Privacy & Security and scroll to Security. An
     "Open Anyway" button is now there, naming the app.
  3. Click it, authenticate, and launch the app again.

If the button is not there, try launching once more first: it only appears
after a blocked attempt and lapses after about an hour.

Or from a terminal:

    xattr -dr com.apple.quarantine CirqAvalonia.app cirq
    open CirqAvalonia.app

Right-click > Open in Finder also works through macOS 14. Apple removed that
bypass in macOS 15 (Sequoia).


Why you are having to do this at all
------------------------------------

The build is unsigned by decision rather than by oversight. Notarization is per
build, not per project: every archive of every release has to go to Apple, come
back, and be stapled individually. That is a step welded onto every release
rather than one afternoon of setup, and releases here currently land within
hours of each other. Apple is not quick at its end either.

The intent has not changed -- a Developer ID certificate, hardened runtime and
a notarized .app bundle -- and when that happens this file goes away.
EOF
  fi

  ( cd "$STAGE"
    if [[ "$rid" == win-* ]]; then
      # zip is not installed everywhere; python3 ships a zipfile module that is, and
      # it preserves the executable bit that Windows ignores anyway.
      if command -v zip >/dev/null 2>&1; then
        zip -qr "$DIST/$name.zip" "$name"
      else
        python3 -c 'import shutil,sys; shutil.make_archive(sys.argv[1], "zip", ".", sys.argv[2])' \
          "$DIST/$name" "$name"
      fi
    else
      # COPYFILE_DISABLE: no ._ AppleDouble files for a Mac's extended attributes.
      COPYFILE_DISABLE=1 tar -czf "$DIST/$name.tar.gz" "$name"
    fi )
done

# One checksum file covering every archive, so a download can be verified.
( cd "$DIST" && sha256sum ./*.zip ./*.tar.gz 2>/dev/null | sed 's|\./||' > SHA256SUMS ) || true

rm -rf "$STAGE"

echo
printf '%-46s %s\n' "ARCHIVE" "SIZE"
printf '%-46s %s\n' "----------------------------------------------" "------"
for f in "$DIST"/*.zip "$DIST"/*.tar.gz; do
  [ -e "$f" ] || continue
  printf '%-46s %s\n' "$(basename "$f")" "$(du -h "$f" | cut -f1)"
done

echo
if [ ${#failed[@]} -gt 0 ]; then
  echo "FAILED: ${failed[*]}"
  exit 1
fi
echo "All ${#RIDS[@]} target(s) published to dist/"
