# Inkling Widget

**Modelos locales** es un widget de escritorio de Windows para ver qué modelos están cargados en los motores de inferencia locales. También puede encender y apagar una instalación existente de Inkling 2 Mini.

## Instalar

Después de compilar el instalador, ejecutá `dist\InklingWidget-Setup-0.1.0-x64.exe` en Windows 10 u 11 de 64 bits y abrí **Modelos locales** desde el menú Inicio. Se instala para tu cuenta, sin permisos de administrador. El instalador trae el Python que usa el widget. Los registros y el estado se guardan en `%LOCALAPPDATA%\InklingWidget\state` y se conservan al desinstalar.

El inventario funciona con los motores locales compatibles que estén en ejecución. Para usar **Encender** con Inkling 2 Mini, necesitás tu instalación de Inkling, con `start-inkling-rdna4.ps1` y `compact-tool-proxy.py`, el ejecutable `ie-serve.exe` y la configuración de Copilot en `%APPDATA%\Code\User\chatLanguageModels.json`. El lanzador de Inkling sigue usando sus propios requisitos y archivos de modelo.

El widget busca esos archivos en las rutas de la instalación original. Si tu instalación usa otras rutas, configurá estas variables de usuario y volvé a abrir el widget.

| Variable | Ruta predeterminada |
| --- | --- |
| `INKLING_WIDGET_INKLING_DIR` | `G:\models\Inkling-2-Mini` |
| `INKLING_WIDGET_ENGINE` | `G:\Programs\rdna4-amd-infer\bin\ie-serve.exe` |

## Estructura del proyecto

| Carpeta | Contenido |
| --- | --- |
| `widget/` | La interfaz WinForms y su manifiesto. |
| `backend/` | El inventario, la telemetría y el control de Inkling en Python. |
| `installer/` | Los scripts de compilación y la configuración del instalador. |
| `tests/` | Las comprobaciones del backend y de la interfaz nativa. |
| `docs/` | Las capturas de referencia. |
| `dist/` | El instalador generado. |
| `state/` | Los registros y el estado del widget al ejecutarlo desde el proyecto. |

`InklingWidget.exe` queda en la raíz para el acceso directo de escritorio existente. Para recompilarlo y ejecutar las comprobaciones básicas, usá estos comandos desde la raíz.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\installer\build-widget.ps1
python -B -m unittest tests.check_copilot_activity tests.check_metric_continuity
python -B -m tests.check_widget_render .\InklingWidget.exe .\dist\render-check
```

La comprobación de capturas necesita Pillow en el Python de desarrollo.

## Compilar el instalador

En Windows, con [Inno Setup](https://jrsoftware.org/isdl.php) 6 o 7 y Windows PowerShell, ejecutá lo siguiente desde la carpeta del proyecto.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\installer\build-installer.ps1
```

El script compila `widget/Dashboard.cs` con el compilador de .NET Framework de Windows, descarga y verifica el Python embebible, y deja el instalador en `dist`. Podés pasar `-Version`, `-InnoCompiler` con la ruta a `ISCC.exe` o `-PythonArchive` con el ZIP x64 oficial de Python 3.14.10 para una compilación sin descarga.
