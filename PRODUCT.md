# Modelos locales

<!-- impeccable:product-schema 1 -->

## Plataforma

Widget flotante de escritorio en Windows. Interfaz WinForms nativa.

## Uso

El widget muestra los modelos que los motores locales confirman como cargados. El usuario puede seleccionar una instancia e inspeccionar su contexto y proceso. El control de encendido y apagado administra la instalación local de Inkling 2 Mini. Las métricas de Copilot siguen a la instancia observada.

## Criterios

La vista compacta muestra estado, un control de encendido y apagado, contexto y velocidad. El presupuesto distingue la entrada de la reserva de salida. El proceso, la VRAM y las sesiones se consultan en Detalles. La velocidad durante el streaming se marca como aproximada y se reemplaza por la medición del motor al finalizar. La ventana y sus controles se dibujan de forma nativa sin un marco de Windows. La lista de sesiones usa métricas locales sin guardar mensajes o código.

Cada unidad aparece junto al valor. Los rótulos y unidades son elementos fijos. El renderizado modifica los números cuando cambia el valor visible, y la telemetría se escribe cuando cambia el estado de una solicitud o una sesión.

El backend posee el inventario, la selección y el estado de los procesos. Consulta las interfaces locales del motor y proyecta un mensaje de vista. El widget intercambia acciones y vistas por tuberías locales y se limita a dibujarlas. El pin de ventana ocupa un icono junto al encendido.
