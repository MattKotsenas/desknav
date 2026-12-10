from pathlib import Path
from PIL import Image
import hashlib

def frames(stage):
    return sorted(Path(".").glob(f"{stage}-*.ppm"))

def unique(paths):
    return len({hashlib.sha256(p.read_bytes()).digest() for p in paths})

result={}
for stage in ("before","light","dark","restored"):
    screen=frames(stage)
    shapes=sorted(Path(".").glob(f"{stage}-*.bgra"))
    result[stage]=(screen,unique(screen),unique(shapes))
    print(f"{stage}: {len(screen)} screenshots, {unique(screen)} distinct, "
          f"{len(shapes)} samples with separate OS color cursor ({unique(shapes)} distinct)")

files=[p for stage in result for p in result[stage][0]]
if files:
    images=[Image.open(p) for p in files]
    images[0].save("native-capture.gif",save_all=True,append_images=images[1:],duration=80,loop=0)

before, *_=result["before"]
restored, *_=result["restored"]
assert before and restored, "No before-and-after capture."
assert before[-1].read_bytes()==restored[-1].read_bytes(), "Restored crop differs from the original."
for stage in ("light","dark"):
    screen, distinct, shapes=result[stage]
    assert screen and distinct>1, f"{stage}: capture did not show a changing OS-rendered cursor."
    for png, path in zip((f"{stage}-start.png",f"{stage}-end.png"),(screen[0],screen[-1])):
        Image.open(path).save(png)
