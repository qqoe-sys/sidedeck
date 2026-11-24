"""
Иконка SideDeck: горизонтальный телефон с панелью цветных кнопок на тёмном квадрате.

Рисует иконку для Windows (pc/SideDeck.Pc/Assets/SideDeck.ico, размеры 16…256) и картинку-превью
(docs/icon.png, 512 px). Для Android та же картинка задана векторно — res/drawable*/ic_launcher*.xml.

Запуск: python scripts/make-icons.py   (нужен Pillow: pip install pillow)

Как рисуем: всё — прямоугольники со скруглёнными углами в «эталонных» координатах 256×256.
Рисуем в 8 раз крупнее и уменьшаем с фильтром LANCZOS — края получаются гладкими.
Маленьким размерам (≤ 32 px) нужен свой вариант: тонкая рамка телефона и 6 плиток там сливаются в кашу,
поэтому рамка толще, а плиток 4 (2×2) — как видно в трее.
"""
from pathlib import Path
from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parent.parent
BG = "#0F172A"        # фон квадрата
FRAME = "#F1F5F9"     # рамка телефона
SCREEN = "#1E293B"    # экран телефона
TILES = ["#22C55E", "#3B82F6", "#F59E0B", "#EC4899", "#8B5CF6", "#06B6D4"]
SS = 8                # во сколько раз рисуем крупнее (сглаживание)


def draw(size: int) -> Image.Image:
    small = size <= 32
    k = size * SS / 256                       # эталонные 256 → пиксели холста
    img = Image.new("RGBA", (size * SS, size * SS), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)

    def box(x0, y0, x1, y1, r, fill=None, outline=None, width=0):
        d.rounded_rectangle([x0 * k, y0 * k, x1 * k, y1 * k], radius=r * k, fill=fill,
                            outline=outline, width=round(width * k))

    box(0, 0, 256, 256, 56, fill=BG)
    # Телефон лёжа: рамка + экран.
    stroke = 20 if small else 12
    px0, py0, px1, py1 = (16, 58, 240, 198) if small else (24, 66, 232, 190)
    box(px0, py0, px1, py1, 28, fill=SCREEN, outline=FRAME, width=stroke)

    # Плитки внутри экрана: сетка cols × rows с зазором gap.
    cols, rows, gap = (2, 2, 14) if small else (3, 2, 10)
    pad = stroke + (10 if small else 12)
    ax0, ay0, ax1, ay1 = px0 + pad, py0 + pad, px1 - pad, py1 - pad
    tw = (ax1 - ax0 - gap * (cols - 1)) / cols
    th = (ay1 - ay0 - gap * (rows - 1)) / rows
    colors = ["#22C55E", "#3B82F6", "#EC4899", "#F59E0B"] if small else TILES
    for r in range(rows):
        for c in range(cols):
            x = ax0 + c * (tw + gap)
            y = ay0 + r * (th + gap)
            box(x, y, x + tw, y + th, 6 if small else 8, fill=colors[r * cols + c])

    return img.resize((size, size), Image.LANCZOS)


def main():
    sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256]
    ico = ROOT / "pc" / "SideDeck.Pc" / "Assets" / "SideDeck.ico"
    ico.parent.mkdir(parents=True, exist_ok=True)
    frames = [draw(s) for s in sizes]
    # Pillow кладёт в .ico все переданные размеры (append_images); 256 — в PNG внутри ICO, как принято в Windows.
    frames[-1].save(ico, format="ICO", sizes=[(s, s) for s in sizes], append_images=frames[:-1])
    preview = ROOT / "docs" / "icon.png"
    draw(512).save(preview)
    print("готово:", ico, preview)


if __name__ == "__main__":
    main()
