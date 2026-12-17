# Contributing to SonarGG

Thanks for taking the time to help! Bug reports, feature ideas and pull requests are welcome.

## Reporting bugs

Open an issue with the **Bug report** template. Please include:

- Your Windows version and .NET runtime version
- Your audio setup (headset / DAC, SteelSeries GG version if relevant)
- Clear steps to reproduce, what you expected, and what happened
- Screenshots or the relevant log excerpt if possible (remove personal paths)

For security issues, please do not open a public issue — email the maintainer or use GitHub's private vulnerability reporting.

## Development setup

Requirements:

- Windows 10 / 11 x64
- [.NET 8.0 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- SteelSeries GG / Sonar installed locally (the mixer drives its audio stack)

```powershell
git clone https://github.com/CHATDOO/SonarGG.git
cd SonarGG
dotnet build -c Release
```

Optional — build with the bundled AI microphone engine (rxvoice):

```powershell
# Clone https://github.com/CHATDOO/rxvoice next to this repository, then:
dotnet build -c Release -p:RxVoiceApoDir=C:\path\to\rxvoice\apo
```

Without `RxVoiceApoDir`, the project still builds — just without the `drivers\rxvoice` engine.

## Tests

```powershell
powershell -ExecutionPolicy Bypass -File tests\run_tests.ps1
```

The tests never install the APO, never write HKLM and never restart audio services: installer scripts are only executed with `-DryRun`. Endpoint-dependent tests are skipped when no active capture endpoint is found.

## Pull requests

- Keep changes focused, one topic per PR.
- Follow the existing code style (C# 12 / .NET 8, WPF, minimal dependencies).
- Run `dotnet build -c Release` and the test suite before opening the PR.
- Describe what changed and why; link related issues.
- New features that touch audio routing, mic processing or the APO bridge should explain how they were tested.

## Licensing

By contributing, you agree that your contributions are licensed under the [MIT License](LICENSE).
