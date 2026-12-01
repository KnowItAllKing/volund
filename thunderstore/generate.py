"""Regenerate with python3 thunderstore/generate.py. Requires librsvg 2 and cairo."""
import ctypes as ct
from pathlib import Path

ROOT = Path(__file__).resolve().parent
P, I, D, S = ct.c_void_p, ct.c_int, ct.c_double, ct.c_char_p
cairo = ct.CDLL("libcairo.so.2")
rsvg = ct.CDLL("librsvg-2.so.2")

def bind(lib, name, result, *args):
    fn = getattr(lib, name)
    fn.restype = result
    fn.argtypes = args
    return fn

surface = bind(cairo, "cairo_image_surface_create", P, I, I, I)
context = bind(cairo, "cairo_create", P, P)
save = bind(cairo, "cairo_surface_write_to_png", I, P, S)
parse = bind(rsvg, "rsvg_handle_new_from_data", P, S, ct.c_size_t, P)
draw = bind(rsvg, "rsvg_handle_render_cairo", I, P, P)
free_context = bind(cairo, "cairo_destroy", None, P)
free_surface = bind(cairo, "cairo_surface_destroy", None, P)
unref = bind(ct.CDLL("libgobject-2.0.so.0"), "g_object_unref", None, P)

def render(name, body, width=256, height=256):
    svg = (f'<svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink" width="{width}" height="{height}">{body}</svg>').encode()
    handle = parse(svg, len(svg), None)
    target = surface(0, width, height)
    ctx = context(target)
    if not handle or not draw(handle, ctx):
        raise RuntimeError("Could not render icon")
    if save(target, str(ROOT / name).encode()) != 0:
        raise OSError("Could not write icon")
    unref(handle)
    free_context(ctx)
    free_surface(target)

def path(d, color):
    return f'<path d="{d}" fill="{color}"/>'

def rect(x, y, w, h, color):
    return f'<rect x="{x}" y="{y}" width="{w}" height="{h}" fill="{color}"/>'

def icon():
    # Hot working face and tapered horn, cut as a single forging.
    body = (path("M21 82 H92 V64 H234 V99 L214 115 Q177 121 172 151 Q170 168 190 177 L209 183 V201 H76 V183 L99 175 Q120 164 114 146 Q110 131 94 124 Q46 118 21 82Z","#abb4a8")
        + path("M21 82 H92 V64 H234 V83 H101 L92 95 H34Z","#ffc075")
        + path("M76 183 H209 V201 H76Z","#788778")
        + path("M127 111 L143 126 L159 111 L143 148Z","#202526"))
    scale = 220 / 213
    body = f'<g transform="translate(128 128) scale({scale}) translate(-127.5 -132.5)">{body}</g>'
    return rect(0, 0, 256, 256, "#202526") + body


if __name__ == "__main__":
    render("icon.png", icon())
