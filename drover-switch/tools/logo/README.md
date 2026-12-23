# Логотип DroverSwitch (DS)

С 0.2.40 — 1:1 стиль логотипа X Swift (синяя схема): тот же фон, белая стеклянная S спереди, D под ней
полупрозрачным штрихом (как диагональ в S у X Swift). gen2.py → ds2.svg / ds2-sm.svg (толще, для 16–32 px).
Рендер — headless Chrome 512×512 прозрачный фон, затем ImageMagick: 16/24/32 из ds2-sm, 48–256 из ds2
→ Resources/DroverSwitch.ico; 128 px → Resources/ds-logo.png (обе программы). concept-0.2.39 — прежний DS на blurple.

С 0.2.40 (финал) — gen3.py → ds3.svg / ds3-sm.svg, SVG со слоями bg / D / plank / S (открываются слоями в Illustrator и Inkscape).
S — векторная обводка буквы из логотипа X Swift (xswift-S/trace.py по tools/logo/blue.png из репо xswift → s_0.80.txt).
Плашка под S укорочена, её концы спрятаны под концами S. ds2/gen2 — промежуточный вариант.

Photoshop (VM windows на NETH-1, Photoshop 2024 25.12): split.py режет ds3.svg на слои L-<слой>.svg → PNG (Chrome),
photoshop/ds.jsx собирает ds-logo.psd (слои bg, D, plank, S, rim). Запуск через COM: photoshop/ds.ps1 в интерактивной сессии
(schtasks /it), файлы в C:\cft\dslogo. Первый запуск может не дождаться старта Photoshop — повторить.

v4 (0.2.41): S — буква из логотипа X Swift как есть (пиксели оригинала по векторному контуру), без «/», поверх D.
Фон — фон X Swift (blue) без знака. Слои: bg | D | тень S | S. Генерация — xswift/tools/logo/layers (compose.py, with_plank=False).
Углы D спрятаны под S: стойка D на x=204, верх 130, низ 396 — подобрано dfit.py (диски радиуса полуширины штриха +3 в углах целиком внутри S).
