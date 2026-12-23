# Логотип DroverSwitch (DS)

В стиле X Swift: сквиркл, стеклянные буквы DS, фон — цвета Discord (blurple).
gen.py → ds.svg (большие размеры) и ds-sm.svg (толще штрих, для 16–32 px).
Рендер — headless Chrome 512×512 с прозрачным фоном, затем ImageMagick:
16/24/32 из ds-sm, 48–256 из ds → Resources/DroverSwitch.ico; 128 px → Resources/ds-logo.png (обе программы).
