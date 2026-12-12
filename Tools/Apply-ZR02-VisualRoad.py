import json, pathlib, shutil
root=pathlib.Path(__file__).resolve().parent.parent
p=root/'GameViewer/Assets/Maps/Zone1/Ground/Layers.json'
data=json.loads(p.read_text(encoding='utf-8-sig'))
assert data['Version']==1 and isinstance(data['Layers'],list)
folder='ZR02VisualRoad'
assert (p.parent/folder/'Landscape.json').is_file()
layers=[x for x in data['Layers'] if x['Folder'].lower()!=folder.lower()]
assert len(layers)<128
layers.append({'Folder':folder,'Kind':'Decoration'})
data['Layers']=layers
backup=p.with_name('Layers.pre-ZR02.json')
if not backup.exists(): shutil.copy2(p,backup)
tmp=p.with_suffix('.tmp')
tmp.write_text(json.dumps(data,ensure_ascii=False,indent=2),encoding='utf-8')
tmp.replace(p)
print('ZR02 overlay registered.')
