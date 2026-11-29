# OSU SR

A fork of [osu!lazer](https://github.com/ppy/osu) focused on continuous play and skillset training:
play a chain of the hardest segments of your local maps, picked for a chosen skillset, with smooth transitions.

Status: early prototype (osu!standard only). See [CLAUDE.md](CLAUDE.md) for the plan and conventions,
and [README.lazer.md](README.lazer.md) for the original osu!lazer README.

Licence: MIT (see [LICENCE](LICENCE)), inherited from osu!lazer. The "osu!" name and assets are not part of this licence.

## Windows zip

- Download: the latest zip is on the [Releases](../../releases) page (unzip, run `osu!.exe`).
- Rebuild on GitHub: Actions > "Release (Windows zip)" > Run workflow, with a tag such as `v0.4.0` (also runs when a `v*` tag is pushed).
- Rebuild locally (.NET 10 SDK): `.\build-zip.ps1` in PowerShell, which writes `OSU-SR-win-x64.zip` at the repo root.
