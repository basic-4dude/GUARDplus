"""Generate a minimal, architectural dark hexagonal GUARD+ icon (.ico)."""

from pathlib import Path
from PIL import Image, ImageDraw


def draw_icon(size: int) -> Image.Image:
    scale = 4
    S = size * scale
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)

    cx = S / 2.0
    cy = S / 2.0
    pad = S * 0.08
    r = S * 0.24

    # Outer sleek matte obsidian squircle base
    d.rounded_rectangle(
        [pad, pad, S - pad, S - pad],
        radius=r,
        fill=(18, 20, 26, 255),
        outline=(64, 72, 86, 255),
        width=max(scale, int(S * 0.03)),
    )

    # Architectural hexagonal perimeter guard frame
    rx = S * 0.265
    ry = S * 0.295
    hex_pts = [
        (cx, cy - ry),
        (cx + rx, cy - ry * 0.50),
        (cx + rx, cy + ry * 0.48),
        (cx, cy + ry),
        (cx - rx, cy + ry * 0.48),
        (cx - rx, cy - ry * 0.50),
    ]
    d.polygon(
        hex_pts,
        fill=(26, 29, 37, 255),
        outline=(226, 232, 240, 255),
        width=max(scale, int(S * 0.038)),
    )

    # Precision "G+" core: clean horizontal/vertical "+" with crisp mint-emerald accent
    arm = S * 0.125
    stroke = max(scale * 2, int(S * 0.068))
    d.line([(cx - arm, cy), (cx + arm, cy)], fill=(238, 241, 247, 255), width=stroke)
    d.line([(cx, cy - arm), (cx, cy + arm)], fill=(74, 222, 128, 255), width=stroke)

    return img.resize((size, size), Image.Resampling.LANCZOS)


def main() -> None:
    root = Path(__file__).resolve().parents[1]
    out = root / "Assets" / "guard_plus.ico"
    out.parent.mkdir(parents=True, exist_ok=True)
    sizes = [256, 128, 64, 48, 32, 24, 16]
    base = draw_icon(256)
    imgs = [draw_icon(s) for s in sizes[1:]]
    base.save(out, format="ICO", append_images=imgs)
    print(f"Generated GUARD+ icon -> {out}")


if __name__ == "__main__":
    main()
