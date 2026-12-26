# Notice

JARVIS is a local-first desktop assistant project. It is an original name and interface. It contains **no ITACHI branding and no Sharingan/Mangekyō or other anime eye motifs**; the cockpit HUD uses neutral reactor rings, ticks and nodes drawn in `src/Jarvis.App/Ui/Theme.cs`.

Parts of the implementation follow techniques and code structure from two MIT-licensed projects, OpenSky and ITACHI. Their copyright and licence notices are in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md). In particular, the Windows installer/uninstaller in `src/Jarvis.Setup/Setup.cs` is adapted from ITACHI's MIT-licensed bootstrapper, with JARVIS-specific names, layout, colours and payload paths. The ITACHI project's own notice says its name "Itachi" and its red eye patterns are **not** covered by its MIT licence; none of those are used here.

Bundled third-party software when you build the installer (Python, Playwright, Chromium, Python packages, .NET runtime) keeps its own licence. Review those licences before distributing a built installer; this file is not legal advice.
