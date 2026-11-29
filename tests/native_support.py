"""Drive the compiled application from Windows test scripts."""

import os
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
STATE = Path(os.environ.get('INKLING_WIDGET_STATE') or ROOT / 'state')
APP = Path(os.environ.get('INKLING_WIDGET_TEST_EXE') or ROOT / 'InklingWidget.exe').resolve()
COPILOT_CONFIG = Path(os.environ['APPDATA']) / 'Code' / 'User' / 'chatLanguageModels.json'
