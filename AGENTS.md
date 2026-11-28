# Reglas del widget

| Regla | Cómo se comprueba |
| --- | --- |
| La fase de inferencia se indica con una flecha junto a su valor de Entrada o Salida. La descripción accesible lleva el nombre de la fase. | `RateArrow` pinta el indicador. `tests/check_widget_render.py` compara capturas nativas y detecta cambios fuera de los símbolos. |
| El origen de los dígitos queda fijo al activar o quitar `≈`. | `NumberLabel` pinta la marca en un espacio reservado. `tests/check_widget_render.py` fija los valores, alterna la aproximación y compara la posición del texto. |
