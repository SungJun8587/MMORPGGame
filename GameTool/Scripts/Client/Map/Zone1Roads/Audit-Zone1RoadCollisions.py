"""Read-only road collision audit; never clears existing blockers."""
import argparse, base64, json, math, struct
from pathlib import Path
from PIL import Image, ImageDraw
from importlib.util import spec_from_file_location, module_from_spec

def _load_bake():
    spec = spec_from_file_location("zone1_road_generator", Path(__file__).with_name("Generate-Zone1RoadChunks.py"))
    module = module_from_spec(spec)
    spec.loader.exec_module(module)
    return module.bake

bake = _load_bake()

def read(p): return json.loads(p.read_text(encoding='utf-8-sig'))
def audit(design, land, world, blocks, texture, out):
    if world['ZoneId'] != 1 or design['coordinateSystem'] != 'world units, top-left origin': raise ValueError('Unexpected zone or coordinates')
    if out.exists(): raise FileExistsError(out)
    w,h,s=world['Width'],world['Height'],world['TileSize']; p=land['PixelsPerUnit']
    if s<=0 or p<=0: raise ValueError('Invalid scale')
    raw=base64.b64decode(world['Tiles'],validate=True); flags=base64.b64decode(world['Blocked'],validate=True)
    if len(raw)!=2*w*h or len(flags)!=w*h: raise ValueError('Invalid grid length')
    tiles=struct.unpack('<'+'H'*(w*h),raw); defs={d['Id']:d['Blocked'] for d in world['TileDefs']}
    if any(t not in defs for t in tiles): raise ValueError('Unknown tile')
    mask=bake(design,land,texture,out/'Chunks'); ox,oy=land['X'],land['Y']
    server=Image.new('L',mask.size); d=ImageDraw.Draw(server)
    for b in blocks['Block']:
        if b['ZoneId']!=1: continue
        x,y=(b['X']-ox)*p,(b['Y']-oy)*p
        if b['Type']=='Circle':
            r=b['R']*p; d.ellipse((x-r,y-r,x+r,y+r),fill=255)
        elif b['Type']=='Rect': d.rectangle((x,y,x+b['W']*p,y+b['H']*p),fill=255)
        else: raise ValueError('Unknown server collider')
    preview=Image.new('RGB',(w,h),(48,55,45)); rows=[]; counts={}
    for j in range(h):
        for i in range(w):
            x,y=(i+.5)*s,(j+.5)*s; px,py=int((x-ox)*p),int((y-oy)*p)
            if not (0<=px<mask.width and 0<=py<mask.height) or not mask.getpixel((px,py)): continue
            k=j*w+i; c=bool(flags[k] or defs[tiles[k]]); v=bool(server.getpixel((px,py)))
            state='both_blocked' if c and v else 'client_only' if c else 'server_only' if v else 'clear'
            counts[state]=counts.get(state,0)+1; preview.putpixel((i,j),{'clear':(215,193,151),'both_blocked':(220,55,55),'client_only':(255,155,40),'server_only':(180,90,240)}[state])
            if c or v: rows.append(dict(cell=[i,j],world=[x,y],state=state,tile=tiles[k]))
    report=dict(method='tile-center sampling; not character-radius or runtime validation',counts=counts,conflicts=rows)
    (out/'RoadAudit.json').write_text(json.dumps(report,indent=2),encoding='utf-8'); preview.resize((w*4,h*4),Image.Resampling.NEAREST).save(out/'RoadAudit.png'); return counts

def main():
    a=argparse.ArgumentParser(); here=Path(__file__).resolve().parent
    for key in ('map','block','landscape','output'): a.add_argument('--'+key,type=Path,required=True)
    a.add_argument('--design',type=Path,default=here/'RoadPaths.json'); a.add_argument('--texture',type=Path,default=here/'StoneTexture.png'); q=a.parse_args()
    print(audit(read(q.design),read(q.landscape),read(q.map),read(q.block),Image.open(q.texture),q.output))
if __name__=='__main__': main()
