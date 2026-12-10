"""Compare OS-provided pointer frames and composited capture at aligned hotspots."""
from pathlib import Path
import sys
import os
from outline_normal_arrow import source

def occupied(path):
    w,h,hx,hy,pixels = source(path)
    return {(x-hx,y-hy):px for y in range(h) for x in range(w)
            if (px:=pixels[y*w+x])[3]}

base = occupied(Path("before-007.bgra"))
if "--yellow" in sys.argv:
    yellow=sum(a>=225 and r>=150 and g>=120 and b+45<min(r,g)
               for b,g,r,a in base.values())
    print(f"Built-in yellow cursor precondition: {yellow} saturated yellow baseline pixels.")
    assert yellow>=10, "The baseline was not the configured yellow pointer."
restored = occupied(Path("restored-007.bgra"))
assert restored==base, "The restored normal arrow differs from the baseline."

for label in ("light","dark"):
    files=sorted(Path(".").glob(label+"-*.bgra"))
    assert files, f"No OS cursor pixels captured in the {label} panel."
    differences = {}
    first_examples = []
    for file in files:
        active=occupied(file)
        changes=[(point,tuple(pixel),tuple(active.get(point,b"")))
                 for point,pixel in base.items() if active.get(point)!=pixel]
        differences[file.name]=len(changes)
        if changes and not first_examples:
            first_examples=changes[:10]
    first,last=min(differences.values()),max(differences.values())
    extras=len(occupied(files[-1]).keys() - base.keys())
    unique=len({f.read_bytes() for f in files})
    print(f"{label}: {len(files)} samples, {unique} different frames, {extras} new border pixels; "
          f"{first}–{last} baseline body pixels changed.")
    expected = 1 if os.environ.get("DESKNAV_EXPECT_STATIC") else 24
    assert unique==expected, f"{label}: expected {expected} distinct outline phases"
    assert extras>0, f"{label}: no added outline"
    if first_examples: print(f"Changed pixels (position, baseline BGRA, animation BGRA): {first_examples}")
    assert last==0, f"{label}: body pixels are not pixel-identical (up to {last} changes)"
