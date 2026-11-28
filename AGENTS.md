# Widget rules

| Rule | How to verify |
| --- | --- |
| An arrow next to the Input or Output value indicates the inference phase. The accessible description names the phase. | `RateArrow` draws the indicator. `tests/check_widget_render.py` compares native screenshots and detects changes outside the indicators. |
| The digits start at the same position when `≈` appears or disappears. | `NumberLabel` draws the mark in reserved space. `tests/check_widget_render.py` holds the values fixed, toggles approximation, and compares text positions. |
| Keep machine-specific paths, credentials, personal data, and runtime artifacts out of everything sent to a remote. Use local configuration and placeholders. Generate screenshots from synthetic fixtures. | `scripts/check_publishable.py` checks Git trees for absolute machine paths, common credentials, and local artifacts. The pre-push hook checks outgoing commits and GitHub Actions checks the branch tip. Review screenshots and other assets before publishing. |
