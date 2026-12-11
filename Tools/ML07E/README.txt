ML07E-2 schema migration
Install Python 3 and openpyxl: py -m pip install openpyxl
Close Excel. Run Migrate.py --root PROJECT first, then --apply. Reference files are inputs only; never overwrite GameData with them. Existing columns preserved; new spawn levels use monster default, grade and respawn zero. Does not add boss spawns or change coordinates. Existing MonsterStat missing columns or ID coverage mismatch stops migration. Backups created on apply. Run XlsxConverter without --incremental after backing up Generated and GameData JSON. No C# build performed.
