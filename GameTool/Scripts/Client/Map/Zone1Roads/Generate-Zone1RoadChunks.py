"""Offline road baker. Requires Python 3 and Pillow."""
import argparse, json, math, re
from pathlib import Path
from PIL import Image, ImageDraw

def curve(points):
    out=[]
    for i in range(len(points)-1):
        a,b,c,d=points[max(0,i-1)],points[i],points[i+1],points[min(len(points)-1,i+2)]
        n=max(2,math.ceil(math.dist(b,c)*2))
        for j in range(n):
            t=j/n
            out.append(tuple(.5*((2*b[k])+(-a[k]+c[k])*t+(2*a[k]-5*b[k]+4*c[k]-d[k])*t*t+(-a[k]+3*b[k]-3*c[k]+d[k])*t**3) for k in range(2)))
    return out+[tuple(points[-1])]

def bake(design, landscape, texture, output):
    ppu=landscape['PixelsPerUnit']; ox=landscape['X']; oy=landscape['Y']
    w,h=[round(landscape[k]*ppu) for k in ('Width','Height')]
    if not (0<w<=8192 and 0<h<=8192 and ppu==design['pixelsPerUnit']): raise ValueError('Invalid canvas or scale mismatch')
    mask=Image.new('L',(w,h)); draw=ImageDraw.Draw(mask); ids=set()
    for p in design['paths']:
        if p['id'] in ids: raise ValueError('Duplicate path ID')
        ids.add(p['id']); pts=p['points']; width=p['width']
        if len(pts)<2 or not math.isfinite(width) or width<=0: raise ValueError('Invalid path')
        if any(len(q)!=2 or not all(math.isfinite(v) for v in q) for q in pts): raise ValueError('Invalid point')
        pts=curve(pts) if p.get('smooth',True) else pts
        pts=[((x-ox)*ppu,(y-oy)*ppu) for x,y in pts]; r=width*ppu/2
        draw.line(pts,fill=255,width=round(2*r),joint='curve')
        for x,y in pts: draw.ellipse((x-r,y-r,x+r,y+r),fill=255)
    texture=texture.convert('RGB'); tw,th=texture.size
    output.mkdir(parents=True,exist_ok=True); (output/'LOD').mkdir(exist_ok=True)
    for y in range(0,h,1024):
        for x in range(0,w,1024):
            cw,ch=min(1024,w-x),min(1024,h-y); tile=Image.new('RGBA',(cw,ch)); alpha=mask.crop((x,y,x+cw,y+ch))
            if alpha.getbbox():
                for ty in range(-(y+round(oy*ppu))%th-th,ch,th):
                    for tx in range(-(x+round(ox*ppu))%tw-tw,cw,tw): tile.paste(texture,(tx,ty))
                tile.putalpha(alpha)
            name=f'{y//1024:03}_{x//1024:03}.png'; tile.save(output/name); tile.resize((max(1,cw//4),max(1,ch//4)),Image.Resampling.LANCZOS).save(output/'LOD'/name)
    (output/'Landscape.json').write_text(json.dumps(landscape,indent=2),encoding='utf-8')
    return mask

def main():
    here=Path(__file__).resolve().parent; parser=argparse.ArgumentParser(); parser.add_argument('--design',type=Path,default=here/'RoadPaths.json'); parser.add_argument('--landscape',type=Path,default=here.parents[3]/'GameViewer/Assets/Maps/Zone1/Ground/ZR02VisualRoad/Landscape.json'); parser.add_argument('--output',type=Path,default=here/'GeneratedRoads'); args=parser.parse_args()
    if args.output.exists(): raise SystemExit('Output already exists; choose a new directory to avoid overwriting assets.')
    design=json.loads(args.design.read_text(encoding='utf-8-sig')); landscape=json.loads(args.landscape.read_text(encoding='utf-8-sig'))
    bake(design,landscape,Image.open(here/'StoneTexture.png'),args.output); print('Generated:',args.output)
if __name__=='__main__': main()
