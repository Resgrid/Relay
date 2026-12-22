## Summary

<!-- What changes and why, written for someone who runs a relay: this section, and nothing else in the description,
becomes the release notes (the GitHub Release text and the Resgrid release-notes receipt). Link the issue: "Fixes #123". -->

## Areas affected

<!-- Tick every part whose behaviour, build or packaging changes. -->

- [ ] Desktop app (`Resgrid.Audio.Relay`)
- [ ] Console host (`Resgrid.Audio.Relay.Console`)
- [ ] Modes, configuration, resilience or telemetry (`Resgrid.Relay.Engine`)
- [ ] Voice, recording, tone-out or TTS (`Resgrid.Audio.Voice`)
- [ ] Windows audio capture, tone detection or radio interface (`Resgrid.Audio.Core`)
- [ ] Resgrid API client (`Providers\Resgrid.Providers.ApiClient`)
- [ ] Packaging: release archives, Docker image or systemd unit
- [ ] None (tooling, CI or docs only)

## Modes affected

- [ ] `smtp`
- [ ] `audio`
- [ ] `radio`
- [ ] `record`
- [ ] `dispatch`

## How it was tested

<!-- Unit tests; manual runs (which mode, platform and grant type). Say what was not tested. -->

## Checklist

- [ ] Tests added or updated; `dotnet build "Resgrid Audio.sln"` and `dotnet test "Resgrid Audio.sln"` pass.
- [ ] The cross-platform console still builds for `net10.0` (Linux, macOS and Docker hosts).
- [ ] New settings have a safe default and are documented in the README (`RESGRID__RELAY__` environment variables).
- [ ] Relays already installed keep working after the update: existing configuration files, stored tokens and data folders.
- [ ] No passwords, tokens, API keys, personal, call or department details in code, logs, screenshots or this description.
