"""Build a probe ANI from the captured Windows normal-arrow BGRA, not a redraw."""
import colorsys
import math
from pathlib import Path
import struct
import sys

PAD = 3
FRAMES = 24
JIFFIES = 4

def chunk(tag, payload):
    return tag + struct.pack("<I", len(payload)) + payload + b"\0" * (len(payload) % 2)

def source(path):
    kind, w, h, pitch, hx, hy = map(int, path.with_suffix(".meta").read_text().split())
    assert kind == 2, f"Expected color cursor, got DXGI format {kind}"
    raw = path.read_bytes()
    assert len(raw) >= pitch*h and 0 <= hx < w and 0 <= hy < h, (w,h,pitch,hx,hy)
    return w, h, hx, hy, [raw[y*pitch+4*x:y*pitch+4*x+4] for y in range(h) for x in range(w)]

def cursor(w, h, hx, hy, pixels):
    # A 32-bit DIB describes XOR rows and a 1-bit AND mask, both bottom-up.
    mask_stride = ((w+31)//32)*4
    rows = range(h-1,-1,-1)
    xor = b"".join(b"".join(pixels[y*w:y*w+w]) for y in rows)
    mask = b"".join(sum((pixels[y*w+x][3] == 0) << (mask_stride*8-1-x)
                         for x in range(w)).to_bytes(mask_stride,"big") for y in rows)
    dib = struct.pack("<IiiHHIIiiII",40,w,h*2,1,32,0,len(xor),0,0,0,0)+xor+mask
    return struct.pack("<HHHBBBBHHII",0,2,1,w,h,0,0,hx,hy,len(dib),22)+dib

def main(baseline, output):
    w,h,hx,hy,original = source(baseline)
    body = {(x,y):pixel for y in range(h) for x in range(w)
            if (pixel:=original[y*w+x])[3]}
    assert body, "The cursor capture was empty."
    # SetSystemCursor uses a 32 px role on this desktop even with a larger ANI.
    # Reuse transparent room inside the native-size canvas instead of letting
    # Windows scale the body. Keep the result anchored at the same screen point.
    min_x,max_x = min(x for x,y in body),max(x for x,y in body)
    min_y,max_y = min(y for x,y in body),max(y for x,y in body)
    dx,dy = max(0,PAD-min_x),max(0,PAD-min_y)
    nw,nh = w,h
    assert max_x+dx+PAD<nw and max_y+dy+PAD<nh, "No room for the full outline at native size."
    occupied = {(x+dx,y+dy):pixel for (x,y),pixel in body.items()}
    # Distance from the original silhouette, not from its bitmap rectangle.
    # Keep partially transparent source pixels too: never paint under them.
    border = {}
    cx = sum(x for x,y in occupied)/len(occupied)
    cy = sum(y for x,y in occupied)/len(occupied)
    for y in range(nh):
        for x in range(nw):
            if (x,y) in occupied:
                continue
            distance2 = min((px-x)**2+(py-y)**2 for px,py in occupied)
            if distance2 < 9:
                angle = math.atan2(y-cy,x-cx)/(2*math.pi)
                alpha = round(250*min(1, (3-math.sqrt(distance2))/.9))
                border[x,y] = angle,alpha

    frames = []
    for phase in range(FRAMES):
        pixels = [b"\0"*4]*(nw*nh)
        for (x,y),(angle,alpha) in border.items():
            red,green,blue = colorsys.hsv_to_rgb((angle-phase/FRAMES)%1,.85,1)
            pixels[y*nw+x] = bytes([round(blue*255),round(green*255),round(red*255),alpha])
        for (x,y),pixel in occupied.items():
            blue,green,red,alpha = pixel
            # DXGI returns premultiplied pixels, but the DIB loader premultiplies
            # straight channels. Invert that step before encoding the cursor.
            assert max(blue,green,red)<=alpha, "Baseline cursor pixels are not premultiplied."
            # The loader truncates the premultiplied channels. Use the first
            # straight value that truncates back to the captured channel.
            straight = [(c*255+alpha-1)//alpha for c in (blue,green,red)]
            pixels[y*nw+x] = bytes([*straight,alpha])
        frames.append(cursor(nw,nh,hx+dx,hy+dy,pixels))

    assert len(set(frames)) == FRAMES
    header = struct.pack("<9I",36,FRAMES,FRAMES,0,0,0,0,JIFFIES,1)
    output.write_bytes(chunk(b"RIFF",b"ACON"+chunk(b"anih",header)+
                             chunk(b"LIST",b"fram"+b"".join(chunk(b"icon",f) for f in frames))))
    output.with_suffix(".cur").write_bytes(frames[0])
    print(f"{w}x{h} baseline, hotspot ({hx},{hy}); {nw}x{nh} animated canvas, "
          f"hotspot ({hx+dx},{hy+dy}), keeps {len(occupied)} nontransparent source pixels")

if __name__ == "__main__":
    main(*map(Path,sys.argv[1:]))
