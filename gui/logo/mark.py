# Знак Zapret: Z-молния. Основа — вариант, доработанный автором в Figma.
# Нижняя половина — точный поворот верхней на 180°, ромб-«пакет» стоит ровно в центре.
# Запуск: python mark.py <папка>  →  app.ico, logo.svg, logo-1024.png, icon-*.png, zmark.txt (контуры для анимации в приложении)
import io, math, struct, sys
from PIL import Image, ImageDraw

TOP = (0x46, 0xC4, 0x8D); BOT = (0x2E, 0x9A, 0x6B); INK = (0x0C, 0x1F, 0x16)
C = 256                                   # центр холста 512×512

def rot(poly): return [(2 * C - x, 2 * C - y) for x, y in poly]

def lerp(a, b, k): return (a[0] + (b[0] - a[0]) * k, a[1] + (b[1] - a[1]) * k)

def geometry(diamond=40.0, gap=28.0):
    # Верхняя половина из Figma: клин-перекладина, переходящий в сужающуюся диагональ
    outer_a, outer_b = (365.5, 172.0), (312.0, 246.0)        # внешний край диагонали
    inner_a, inner_b = (310.0, 172.0), (274.0, 208.0)        # внутренний край
    # Конец диагонали — линия x − y = k, параллельная грани ромба. Отодвигаем её на gap от ромба.
    k = diamond + gap * math.sqrt(2)
    def cut(a, b):                                           # точка на отрезке, где x − y = k
        fa, fb = a[0] - a[1] - k, b[0] - b[1] - k
        return lerp(a, b, fa / (fa - fb))
    top = [(85.0, 124.0), (428.5, 124.0), outer_a, cut(outer_a, outer_b), cut(inner_a, inner_b), inner_a, (152.5, 172.0)]
    d = diamond
    packet = [(C, C - d), (C + d, C), (C, C + d), (C - d, C)]
    barrier = [(88.0, 240.0), (182.0, 240.0), (166.0, 272.0), (88.0, 272.0)]   # «стена», которую Z проскакивает
    return {"top": top, "bottom": rot(top), "packet": packet, "wall_left": barrier, "wall_right": rot(barrier)}

TILE_RADIUS = 104 / 480                   # скругление плитки из Figma, в долях стороны

def draw(size, parts, scale=1.0, ss=16):
    """Плитка с градиентом и знаком. scale > 1 — крупнее знак (для мелких размеров)."""
    S = size * ss
    grad = Image.new("RGBA", (1, S))
    for y in range(S):
        k = y / (S - 1)
        grad.putpixel((0, y), tuple(int(TOP[i] + (BOT[i] - TOP[i]) * k) for i in range(3)) + (255,))
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    mask = Image.new("L", (S, S), 0)
    ImageDraw.Draw(mask).rounded_rectangle([0, 0, S - 1, S - 1], radius=TILE_RADIUS * S, fill=255)
    img.paste(grad.resize((S, S)), (0, 0), mask)
    d = ImageDraw.Draw(img)
    # Знак занимает 480 из 512 в Figma (плитка с полями 16): переводим в полный размер плитки
    f = S / 480 * scale
    for poly in parts:
        d.polygon([((x - C) * f + S / 2, (y - C) * f + S / 2) for x, y in poly], fill=INK + (255,))
    return img.resize((size, size), Image.LANCZOS)

def parts_for(size, g):
    # В крошечных размерах «стена» сливается в шум: оставляем Z и пакет и чуть увеличиваем знак
    if size <= 24: return [g["top"], g["bottom"], g["packet"]], 1.12
    return list(g.values()), 1.0

def svg(g, size=512):
    f = size / 480
    path = lambda p: "M" + " L".join(f"{(x - C) * f + size / 2:.1f} {(y - C) * f + size / 2:.1f}" for x, y in p) + " Z"
    body = "".join(f'<path d="{path(p)}" fill="#0C1F16"/>' for p in g.values())
    return (f'<svg xmlns="http://www.w3.org/2000/svg" width="{size}" height="{size}" viewBox="0 0 {size} {size}">'
            '<defs><linearGradient id="g" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#46C48D"/>'
            '<stop offset="1" stop-color="#2E9A6B"/></linearGradient></defs>'
            f'<rect width="{size}" height="{size}" rx="{TILE_RADIUS * size:.1f}" fill="url(#g)"/>{body}</svg>')

def ico(path, frames):
    blobs = []
    for s in sorted(frames):
        if s >= 256:                       # большой кадр — PNG, так принято
            b = io.BytesIO(); frames[s].save(b, "PNG"); blobs.append((s, b.getvalue())); continue
        # Мелкие кадры — классический BMP: иконка в трее читается старым механизмом Windows, PNG он не понимает
        px = frames[s].convert("RGBA").load()
        rows = b"".join(bytes(c for x in range(s) for c in (px[x, y][2], px[x, y][1], px[x, y][0], px[x, y][3]))
                        for y in range(s - 1, -1, -1))
        stride = ((s + 31) // 32) * 4      # маска прозрачности пустая: прозрачность в альфа-канале
        hdr = struct.pack("<IiiHHIIiiII", 40, s, s * 2, 1, 32, 0, len(rows) + stride * s, 0, 0, 0, 0)
        blobs.append((s, hdr + rows + bytes(stride * s)))
    head = struct.pack("<HHH", 0, 1, len(blobs)); off = 6 + 16 * len(blobs); body = b""
    for s, data in blobs:
        head += struct.pack("<BBBBHHII", s % 256, s % 256, 0, 0, 1, 32, len(data), off); off += len(data); body += data
    open(path, "wb").write(head + body)

def wpf_paths(g):
    """Контуры для анимации в окне: в координатах 512×512, как в Figma."""
    fmt = lambda p: "M" + " L".join(f"{x:.1f},{y:.1f}" for x, y in p) + " Z"
    return "\n".join(f"{k} {fmt(p)}" for k, p in g.items())

if __name__ == "__main__":
    out = sys.argv[1]; g = geometry(); frames = {}
    for s in (16, 20, 24, 32, 40, 48, 64, 128, 256):
        parts, scale = parts_for(s, g)
        frames[s] = draw(s, parts, scale); frames[s].save(f"{out}/icon-{s}.png")
    draw(1024, list(g.values())).save(f"{out}/logo-1024.png")
    ico(f"{out}/app.ico", {s: frames[s] for s in (16, 20, 24, 32, 40, 48, 64, 256)})
    open(f"{out}/logo.svg", "w").write(svg(g))
    open(f"{out}/zmark.txt", "w").write(wpf_paths(g))
