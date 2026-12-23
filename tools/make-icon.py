"""Draws the icon of the app. Needs Pillow. Run: python tools/make-icon.py"""

from pathlib import Path

from PIL import Image, ImageDraw

SIZES = [16, 20, 24, 32, 40, 48, 64, 128, 256]
OVERSAMPLING = 8
BLUE, PAGE, LINE = "#2563EB", "#FFFFFF", "#A9B8D4"
REMOVED, ADDED = "#E5484D", "#2B9A66"


def draw(size: int) -> Image.Image:
    """Two pages next to each other that differ in one line. Everything sits on whole pixels."""
    scale = OVERSAMPLING
    image = Image.new("RGBA", (size * scale, size * scale))
    canvas = ImageDraw.Draw(image)

    def box(x: int, y: int, width: int, height: int, radius: float, colour: str) -> None:
        canvas.rounded_rectangle(
            (x * scale, y * scale, (x + width) * scale - 1, (y + height) * scale - 1), radius * scale, colour)

    box(0, 0, size, size, size * 0.2, BLUE)
    margin = max(2, round(size * 0.13))
    gap = max(1, round(size * 0.07)) if size % 2 else max(2, round(size * 0.035) * 2)
    width = (size - 2 * margin - gap) // 2
    top = max(2, round(size * 0.17))
    height = size - 2 * top

    lines = 3 if size < 32 else 5
    changed = lines // 2
    thickness = max(1, round(height / (lines * 2 + 1)))
    space = (height - lines * thickness) / (lines + 1)
    inset = max(1, round(size * 0.05))
    for x, colour in ((margin, REMOVED), (size - margin - width, ADDED)):
        box(x, top, width, height, size * 0.04, PAGE)
        for i in range(lines):
            y = top + round(space * (i + 1) + thickness * i)
            if i == changed:
                box(x, y, width, thickness, 0, colour)
            else:
                box(x + inset, y, width - 2 * inset, thickness, 0, LINE)

    return image.resize((size, size), Image.Resampling.BOX)


if __name__ == "__main__":
    target = Path(__file__).parent.parent / "src/ICompare.App/ICompare.ico"
    images = [draw(size) for size in SIZES]
    images[-1].save(target, sizes=[(size, size) for size in SIZES], append_images=images[:-1])
    print(target)
