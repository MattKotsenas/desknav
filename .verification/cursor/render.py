import colorsys
import ctypes as C
import math
import struct
from pathlib import Path

cairo = C.CDLL("libcairo.so.2")
gif = C.CDLL("libgif.so.7")
P, I, D, S, U = C.c_void_p, C.c_int, C.c_double, C.c_char_p, C.c_uint

def bind(lib, name, result, *args):
    f = getattr(lib, name)
    f.restype, f.argtypes = result, args
    return f

def ca(name, result, *args):
    return bind(cairo, "cairo_" + name, result, *args)

w, h = 560, 332
surface = ca("image_surface_create", P, I, I, I)(0, w, h)
ctx = ca("create", P, P)(surface)
data = ca("image_surface_get_data", P, P)
flush = ca("surface_flush", None, P)
write_png = ca("surface_write_to_png", I, P, S)
rgba = ca("set_source_rgba", None, P, D, D, D, D)
move = ca("move_to", None, P, D, D)
line = ca("line_to", None, P, D, D)
arc = ca("arc", None, P, D, D, D, D, D)
close = ca("close_path", None, P)
fill = ca("fill", None, P)
stroke = ca("stroke", None, P)
setw = ca("set_line_width", None, P, D)
font = ca("select_font_face", None, P, S, I, I)
size = ca("set_font_size", None, P, D)
show = ca("show_text", None, P, S)
save = ca("save", None, P)
restore = ca("restore", None, P)
translate = ca("translate", None, P, D, D)
rect = ca("rectangle", None, P, D, D, D, D)
paint = ca("paint", None, P)
ca("set_line_join", None, P, I)(ctx, 1)

def color(hexcode, a=1):
    rgba(ctx, *(int(hexcode[i:i+2], 16)/255 for i in (0, 2, 4)), a)

def rounded(x,y,width,height,r,c):
    if r > 0:
        for xx,yy,angle in [(x+width-r,y+r,-90),(x+width-r,y+height-r,0),
                            (x+r,y+height-r,90),(x+r,y+r,180)]:
            arc(ctx,xx,yy,r,math.radians(angle),math.radians(angle+90))
        close(ctx)
    else:
        rect(ctx,x,y,width,height)
    color(c); fill(ctx)

def text(x,y,value,c,pt=11,bold=False,mono=False):
    font(ctx, b"DejaVu Sans Mono" if mono else b"DejaVu Sans", 0, int(bold))
    size(ctx,pt); move(ctx,x,y); color(c); show(ctx,value.encode())

def hairline(x,y,width,c):
    rect(ctx,x,y,width,1); color(c); fill(ctx)

class GifColor(C.Structure):
    _fields_ = [("r", C.c_ubyte),("g", C.c_ubyte),("b", C.c_ubyte)]

opn = bind(gif,"EGifOpenFileName",P,S,I,C.POINTER(I))
screen = bind(gif,"EGifPutScreenDesc",I,P,I,I,I,I,P)
ext = bind(gif,"EGifPutExtension",I,P,I,I,P)
img = bind(gif,"EGifPutImageDesc",I,P,I,I,I,I,C.c_bool,P)
row = bind(gif,"EGifPutLine",I,P,P,I)
clr_map = bind(gif,"GifMakeMapObject",P,I,P)
free_map = bind(gif,"GifFreeMapObject",None,P)
end = bind(gif,"EGifCloseFile",I,P,C.POINTER(I))
quant = bind(gif,"GifQuantizeBuffer",I,U,U,C.POINTER(I),P,P,P,P,P)
ver = bind(gif,"EGifSetGifVersion",None,P,C.c_bool)
ext_lead = bind(gif,"EGifPutExtensionLeader",I,P,I)
ext_block = bind(gif,"EGifPutExtensionBlock",I,P,I,P)
ext_tail = bind(gif,"EGifPutExtensionTrailer",I,P)

def ok(rc):
    if rc != 1:
        raise RuntimeError(f"giflib returned {rc}")

def gif_frame(phase, delay):
    raw = frame(phase)
    pixels = C.create_string_buffer(w*h)
    colors = (GifColor * 256)()
    n = I(256)
    ok(quant(w,h,C.byref(n),raw[2::4],raw[1::4],raw[0::4],pixels,colors))
    cmap = clr_map(256,colors)
    if not cmap:
        raise RuntimeError("could not allocate palette")
    ok(ext(out,0xf9,4,struct.pack("<BHB",4,delay,0)))
    ok(img(out,0,0,w,h,False,cmap))
    free_map(cmap)
    for y in range(h):
        ok(row(out,C.byref(pixels,y*w),w))

# Points are normalized to a 32 px cursor. The first vertex is the hotspot.
ARROWS = [
    [(5,4), (5,26), (11,21), (16,30), (20,28), (15,19), (23,18)],
    [(5,4), (8,24), (13,19), (20,27), (23,24), (17,17), (24,15)],
]
HOTSPOT = ARROWS[0][0]
STEPS = 24

def outline(points):
    move(ctx, *points[0])
    for point in points[1:]:
        line(ctx, *point)
    close(ctx)

ca("set_line_cap", None, P, I)(ctx, 1)
scale = ca("scale", None, P, D, D)
new_surface = ca("image_surface_create", P, I, I, I)
destroy_surface = ca("surface_destroy", None, P)
new_context = ca("create", P, P)
destroy_context = ca("destroy", None, P)
set_operator = ca("set_operator", None, P, I)

def cursor(points, x, y, phase, zoom=1):
    save(ctx)
    translate(ctx, x, y)
    scale(ctx, zoom, zoom)
    outline(points); color("18212c"); setw(ctx, 4.1); stroke(ctx)

    edges = list(zip(points, points[1:] + points[:1]))
    lengths = [math.dist(a, b) for a, b in edges]
    perimeter = sum(lengths)
    walked = 0.0
    # Walk the hue around the contour at constant distance per frame.
    for ((ax, ay), (bx, by)), length in zip(edges, lengths):
        steps = max(2, math.ceil(length * 2))
        for i in range(steps):
            lo, hi = i / steps, (i + 1) / steps
            move(ctx, ax + (bx-ax)*lo, ay + (by-ay)*lo)
            line(ctx, ax + (bx-ax)*hi, ay + (by-ay)*hi)
            hue = ((walked + length * (lo + hi) / 2) / perimeter - phase) % 1
            rgba(ctx, *colorsys.hsv_to_rgb(hue, .76, 1), 1)
            setw(ctx, 2.7); stroke(ctx)
        walked += length
    outline(points); color("ffffff"); fill(ctx)
    restore(ctx)

def frame(phase):
    color("e8ebf1"); paint(ctx)
    text(24,34,"Rainbow road", "192536", 24, True)
    text(25,55,"Pointer mode  /  color travels around a fixed tip", "4b5e73", 11)
    for index, label in enumerate(("A  Familiar arrow","B  Swept arrow")):
        x = 24 + index*262
        text(x,81,label,"192536",13,True)
        for y,dark in [(94,False),(194,True)]:
            bg, rim, fg, tile = ("212b3b","34465b","f0f3f8","34465b") if dark else ("f8fafc","cbd5e0","26364a","e7edf5")
            rounded(x,y,250,90,8,rim)
            rounded(x+1,y+1,248,88,7,bg)
            rounded(x+13,y+17,123,56,5,tile)
            text(x+24,y+39,"Open file",fg,11)
            text(x+24,y+57,"32 px cursor",fg,9)
            cursor(ARROWS[index], x+99, y+28, phase)
            cursor(ARROWS[index], x+164, y+14, phase, 2)
    hairline(24,299,512,"cbd5e0")
    text(25,319,"Left: actual size. Right: 2× detail. Static outline for reduced motion.","4b5e73",11)
    flush(surface)
    return C.string_at(data(surface), w*h*4)

def chunk(tag, payload):
    return tag + struct.pack("<I",len(payload)) + payload + (b"\0" if len(payload)%2 else b"")

def dib_cursor(points, phase):
    global ctx
    edge=32
    layer=new_surface(0,edge,edge)
    previous=ctx
    ctx=new_context(layer)
    ca("set_line_join",None,P,I)(ctx,1)
    ca("set_line_cap",None,P,I)(ctx,1)
    set_operator(ctx,0); paint(ctx); set_operator(ctx,2)
    cursor(points,0,0,phase)
    flush(layer)
    pixels=bytearray(C.string_at(data(layer),edge*edge*4))
    destroy_context(ctx); destroy_surface(layer); ctx=previous
    # Cairo uses premultiplied BGRA; a cursor DIB stores straight BGRA.
    for i in range(0,len(pixels),4):
        a=pixels[i+3]
        if 0<a<255:
            for c in range(3):
                pixels[i+c]=min(255,(pixels[i+c]*255+a//2)//a)
    xor=b"".join(pixels[y*edge*4:(y+1)*edge*4] for y in reversed(range(edge)))
    mask=b"".join(int("".join("1" if pixels[(y*edge+x)*4+3]==0 else "0" for x in range(edge)),2).to_bytes(4,"big") for y in reversed(range(edge)))
    dib=struct.pack("<IiiHHIIiiII",40,edge,edge*2,1,32,0,len(xor),0,0,0,0)+xor+mask
    return struct.pack("<HHHBBBBHHII",0,2,1,edge,edge,0,0,*HOTSPOT,len(dib),22)+dib

def ani(points):
    # 24 frames × 4 jiffies (1/60 s) = 1.6 seconds.
    header=struct.pack("<9I",36,STEPS,STEPS,0,0,0,0,4,1)
    frames=b"".join(chunk(b"icon",dib_cursor(points,i/STEPS)) for i in range(STEPS))
    return chunk(b"RIFF",b"ACON"+chunk(b"anih",header)+chunk(b"LIST",b"fram"+frames))

def create_gif(name, phases):
    global out
    out=opn(name,0,C.byref(I()))
    if not out:
        raise RuntimeError("could not open output")
    ver(out,True); ok(screen(out,w,h,8,0,None))
    ok(ext_lead(out,0xff)); ok(ext_block(out,11,b"NETSCAPE2.0"))
    ok(ext_block(out,3,b"\x01\x00\x00")); ok(ext_tail(out))
    for i in phases:
        gif_frame(i/STEPS,7 if i%3 != 2 else 6)
    ok(end(out,C.byref(I())))

create_gif(b"rainbow-road.gif",range(STEPS))
frame(0)
assert write_png(surface,b"rainbow-road-still.png")==0
for name,points in zip(("familiar","swept"),ARROWS):
    Path(f"{name}.ani").write_bytes(ani(points))
    Path(f"{name}-static.cur").write_bytes(dib_cursor(points,0))
