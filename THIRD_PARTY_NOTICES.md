# Third-party notices

## OpenSky

Technique and structure adapted for browser control: isolated "control world" locator, per-tab control locks, native input guard, human pointer motion, read-before-click checks. The reference checkout was consulted locally for study and is not distributed with this project.

```
MIT License

Copyright (c) 2026 Saad Kamal and Opensky contributors

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## ITACHI

Style reference for the cockpit shell and the basis of the adapted installer/uninstaller in `src/Jarvis.Setup/Setup.cs` (MIT-licensed source only). The ITACHI name and its Sharingan/Mangekyō eye patterns are not MIT-licensed and are **not** used here. ITACHI's own NOTICE excludes its name and red eye patterns from its MIT licence; the reference checkout was consulted locally for study and is not distributed with this project.

```
MIT License

Copyright (c) 2026 the ITACHI project

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Libraries and runtimes

- **Microsoft.Data.Sqlite / SQLitePCLRaw / SQLite** — MIT-style licences; restored from NuGet at build time.
- **xUnit, Microsoft.NET.Test.Sdk** — test-only dependencies, not shipped.
- **Python 3.12** — Python Software Foundation License; the embeddable runtime is downloaded by `windows/package.ps1` and bundled in the installer.
- **Playwright for Python, greenlet, pyee** — Apache-2.0 / MIT; installed into the bundled runtime by `windows/package.ps1`. Their licence files remain in the installed package metadata.
- **Chromium** — downloaded by Playwright for the bundled browser; its licence and third-party notices ship inside the browser distribution. Review them before redistributing a built installer.

These components keep their own licences; this project's notices do not override them.
