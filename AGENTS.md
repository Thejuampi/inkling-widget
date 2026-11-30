# Widget rules

| Rule | How to verify |
| --- | --- |
| An arrow next to the Input or Output value indicates the inference phase. The accessible description names the phase. | `RateArrow` draws the indicator. `tests/check_widget_render.py` compares native screenshots and detects changes outside the indicators. |
| The digits start at the same position when `≈` appears or disappears. | `NumberLabel` draws the mark in reserved space. `tests/check_widget_render.py` holds the values fixed, toggles approximation, and compares text positions. |
| Keep machine-specific paths, credentials, personal data, and runtime artifacts out of everything sent to a remote. Use local configuration and placeholders. Generate screenshots from synthetic fixtures. | `scripts/check_publishable.py` checks Git trees for absolute machine paths, common credentials, and local artifacts. The pre-push hook and GitHub Actions use `scripts/check_outgoing.py` to check every introduced commit. Review screenshots and other assets before publishing. |
| Compile the widget, backend, supervisor, and relay into the same C# executable. Keep Python in development scripts and tests. | The installer packages only `InklingWidget.exe`. `scripts/check_runtime_boundary.py` checks every introduced commit through `scripts/check_outgoing.py`. GitHub Actions also runs `tests/check-native.ps1` with a standalone executable and an empty `PATH`. |
| Register the minimal profile in OpenCode's native agent catalog so a new Desktop session can use it from the standard shortcut. | `tests/check-native.ps1` validates the agent, default model, and loopback provider in the native profile. Verify initial prompt usage through the installed Desktop service when changing the profile. |
