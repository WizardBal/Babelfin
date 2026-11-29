## Summary

<!-- One line: what changes and why. -->

## How it was checked

- [ ] `dotnet build plugin/src/Jellyfin.Plugin.Babelfin/Jellyfin.Plugin.Babelfin.csproj -c Release --warnaserror`
- [ ] `dotnet test plugin/tests/Babelfin.Engine.Tests/Babelfin.Engine.Tests.csproj -c Release`
- [ ] `dotnet run --project plugin/bindtest/app/App.csproj -c Release`
- [ ] `python -X utf8 tools/tests/ui-smoke/run.py`

## Checklist

- [ ] Documentation is updated where behaviour changed.
- [ ] Translations are updated in every locale where UI text changed.
- [ ] No version bump, unless this is a release change.
