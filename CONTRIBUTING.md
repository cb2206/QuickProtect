# Contributing to QuickProtect

Thanks for helping out! Bug reports and ideas are welcome as
[issues](https://github.com/cb2206/QuickProtect/issues). Before you start on
something big, it helps to open one, so we can talk about the direction first.

## Pull requests

- Branch from `dev` and target `dev`. `main` only receives releases.
- Keep a pull request small and about one thing. Two features are two pull
  requests.
- Say what changes for the user and how you tested it. A screenshot helps when
  the UI changes.
- The tests run on every pull request (on your first one, after the maintainer
  starts them). The "PR gate" check must be green before it is merged.

## Two apps

`macos/` (Swift) and `dotnet/` (Windows and Linux) are separate
implementations of the same app, and features are meant to exist in both. You
don't have to write both: a macOS-only pull request is welcome, just say so in
the description. The same goes for Windows/Linux only.
[docs/PARITY.md](docs/PARITY.md) tracks where the two stand, so please update
it when you add or change a feature. List what users will notice under "Coming
in the next release" in the [README](README.md) too: "Features" there only holds
what is already released.

## Checks

Run the ones for the app you changed. Setup is described in the
[macOS](macos/README.md) and [Windows/Linux](dotnet/README.md) READMEs.

macOS, from `macos/`:

```bash
xcodegen generate
xcodebuild test -scheme QuickProtect -destination 'platform=macOS' -quiet
swiftlint --strict
```

Windows/Linux, from the repository root:

```bash
dotnet format dotnet/QuickProtect.sln --verify-no-changes
dotnet test dotnet/QuickProtect.sln
```

If a test fails, please fix the code rather than loosening the test.

## Text in the app

The apps ship in English, German, French, Spanish, Dutch, Italian and Brazilian
Portuguese, and new UI text needs all seven.

- **macOS:** add the text to `macos/tools/gen_localizations.py` and run
  `python3 macos/tools/gen_localizations.py`. It generates
  `Localizable.xcstrings`, so don't edit that file by hand.
- **Windows/Linux:** add the text to every `Resources*.resx` file in
  `dotnet/src/QuickProtect.App/Localization/`.

## License

Contributions are released under the repository's [MIT License](LICENSE).
