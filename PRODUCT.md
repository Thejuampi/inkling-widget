# Local Models

<!-- impeccable:product-schema 1 -->

## Platform

A floating Windows desktop widget built with native WinForms controls.

## Use

The widget shows the models that local inference runtimes report as loaded. Users can select an instance to inspect its context and process. The power control manages the local Inkling 2 Mini installation. Copilot and OpenCode metrics follow the monitored instance.

## Design criteria

The compact view shows status, a power control, context usage, and throughput. The context budget distinguishes input from the output reserve. Details shows the process, VRAM, and sessions. Streaming throughput appears as an estimate and switches to the runtime's measurement when generation finishes. The widget uses native controls in a frameless window. The session list uses local metrics without storing messages or code.

Each unit appears next to its value. Labels and units stay fixed as values update. The widget repaints numbers when their displayed values change. The backend writes telemetry when a request or session changes state.

The C# backend owns the model inventory, selection, and process state. It queries the local runtime interfaces and sends view data to the widget. Both run from the same compiled executable and exchange actions and view data over local pipes. The supervisor owns the Inkling process and the loopback inference relay. The window pin sits next to the power control.
