# DS07C Server data bundle

Requires DS04, DS05B and DS07B. Python 3.8+. Run from repository root:

```
python GameTool/Scripts/Server/Data/ServerDataBundle.py initialize --source GameData --output C:/Private/ServerData --secrets C:/Private/secrets.json --release <64 lowercase hex release ID>
python GameTool/Scripts/Server/Data/ServerDataBundle.py verify --root C:/Private/ServerData
python GameTool/Scripts/Server/Data/Test-ServerDataBundle.py --source GameData
```

Source must already have a valid server Manifest.json. Only manifest-listed JSON and Manifest.json are copied into each role's GameData. The client version is derived with the existing public export policy. Gateway Data settings require both versions; Zone requires its manifest. Verify compares both server copies and all baseline configs. This is a replacement for DS07B initialization/verification when data is included, not an in-place migration. Copy role contents into fresh DS07A role directories, then run each server with its own role directory as working directory. Do not overlay a running server. Verify the assembled directory again. Account and Patch settings are baseline only; release ID is not verified against PatchStore. PatchStore, TLS certificates, runtime prerequisites and database provisioning remain external. Windows ACL must be set by operator. Configs contain plaintext secrets. Use a trusted private output parent and quiescent source; no concurrent writers. Output is reserved exclusively but not crash-atomic; interrupted bundles must not be used without verification. No production network or multi-Gateway policy changes. Python tests do not establish .NET runtime compatibility.
