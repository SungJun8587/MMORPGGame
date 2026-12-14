"""CH06C guarded source migration. Run from repository root."""
import argparse
from pathlib import Path
import codecs
import difflib

REPLACEMENTS = {'App/Render/LandscapeGround.cs': [('public LandscapeGround(string root) {',
                                    'public LandscapeGround(string root, int worldWidth = 500, int '
                                    'worldHeight = 500) {'),
                                   ('new LandscapeGroundRegion(directory)',
                                    'new LandscapeGroundRegion(directory, worldWidth, worldHeight)'),
                                   ('public LandscapeGroundRegion(string dir) {',
                                    'public LandscapeGroundRegion(string dir, int worldWidth, int '
                                    'worldHeight) {'),
                                   ('LandscapeRegion.Load(dir);',
                                    'LandscapeRegion.Load(dir, worldWidth, worldHeight);')],
 'App/Render/MapScene.cs': [('if (map.ZoneId == 1 && map.Width * map.TileSize == 500 && map.Height * '
                             'map.TileSize == 500)\n'
                             '                _landscape = new LandscapeGround(Path.Combine(dir, "Zone1", '
                             '"Ground"));',
                             'var landscapeRoot = Path.Combine(dir, "Zone" + '
                             'map.ZoneId.ToString(System.Globalization.CultureInfo.InvariantCulture), '
                             '"Ground");\n'
                             '            double landscapeWidth = (double)map.Width * map.TileSize;\n'
                             '            double landscapeHeight = (double)map.Height * map.TileSize;\n'
                             '            if (landscapeWidth >= 1 && landscapeHeight >= 1 &&\n'
                             '                landscapeWidth <= int.MaxValue && landscapeHeight <= '
                             'int.MaxValue &&\n'
                             '                (File.Exists(Path.Combine(landscapeRoot, "Layers.json")) ||\n'
                             '                 File.Exists(Path.Combine(landscapeRoot, "Landscape.json")) '
                             '||\n'
                             '                 File.Exists(Path.Combine(landscapeRoot, "RemasterWorld", '
                             '"Landscape.json"))))\n'
                             '                _landscape = new LandscapeGround(landscapeRoot, '
                             '(int)landscapeWidth, (int)landscapeHeight);')],
 'MapCore/LandscapeLayout.cs': [('public void Validate()\n    {',
                                 'public void Validate() => Validate(500, 500);\n'
                                 '    public void Validate(int worldWidth, int worldHeight)\n'
                                 '    {'),
                                ('Width>500 || Height>500 || X>500-Width || Y>500-Height',
                                 'worldWidth<1 || worldHeight<1 || Width>worldWidth || Height>worldHeight || '
                                 'X>worldWidth-Width || Y>worldHeight-Height || Width>(int.MaxValue-1023)/16 '
                                 '|| Height>(int.MaxValue-1023)/16'),
                                ('Landscape region outside Zone1 or invalid resolution',
                                 'Landscape region outside world or invalid resolution'),
                                ('if (EmptyChunks == null)',
                                 'if ((long)Columns * Rows > int.MaxValue) throw new '
                                 'InvalidDataException("Too many landscape chunks");\n'
                                 '        if (EmptyChunks == null)'),
                                ('public static LandscapeRegion Load(string dir)\n    {',
                                 'public static LandscapeRegion Load(string dir) => Load(dir, 500, 500);\n'
                                 '    public static LandscapeRegion Load(string dir, int worldWidth, int '
                                 'worldHeight)\n'
                                 '    {'),
                                ('region.Validate(); return region;',
                                 'region.Validate(worldWidth, worldHeight); return region;'),
                                ('public void Save(string dir) { Validate();',
                                 'public void Save(string dir) => Save(dir, 500, 500);\n'
                                 '    public void Save(string dir, int worldWidth, int worldHeight) { '
                                 'Validate(worldWidth, worldHeight);')]}

def transform(name, source):
    for old, new in REPLACEMENTS[name]:
        if source.count(new) == 1:
            continue
        if source.count(old) != 1:
            raise ValueError(f"{name}: expected exactly one matching source pattern: {old[:100]}")
        source = source.replace(old, new, 1)
    return source

def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--root", type=Path, default=Path("GameViewer"))
    parser.add_argument("--apply", action="store_true")
    args = parser.parse_args()
    changes = []
    for name in REPLACEMENTS:
        path = args.root / name
        raw = path.read_bytes()
        source = raw.decode("utf-8-sig")
        crlf = "\r\n" in source
        source = source.replace("\r\n", "\n")
        updated = transform(name, source)
        if updated != source:
            changes.append((path, raw, updated.replace("\n", "\r\n") if crlf else updated))
            print("".join(difflib.unified_diff(source.splitlines(True), updated.splitlines(True), str(path), str(path))))
    if not args.apply:
        print("Dry run; no files changed.")
        return
    for path, raw, _ in changes:
        backup = path.with_name(path.name + ".ch06c.bak")
        if backup.exists():
            raise FileExistsError(backup)
    for path, raw, _ in changes:
        path.with_name(path.name + ".ch06c.bak").write_bytes(raw)
    for path, _, updated in changes:
        path.write_bytes(codecs.BOM_UTF8 + updated.encode("utf-8"))
    print(f"Updated {len(changes)} files.")

if __name__ == "__main__":
    main()
