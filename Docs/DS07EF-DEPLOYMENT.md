# DS07E/F — offline deployment preflight

Requires DS07A–D2 tools, Python 3 and OpenSSL on PATH. Use trusted, quiescent input directories and a separately trusted RSA public key. The binary input contains four role directories from DS07A; data is the DS07C bundle; store is the DS06 signed PatchStore. The output must not exist. Protect it with private ACLs on Windows before use. Do not run as an untrusted shared user.

```
python GameTool/Scripts/Server/Deployment/ServerDeployment.py assemble --binary C:/Private/Binaries --data C:/Private/ServerData --store C:/Private/PatchStore --output C:/Private/Deploy --key C:/Private/public.pem --rid win-x64
python GameTool/Scripts/Server/Deployment/ServerDeployment.py verify --root C:/Private/Deploy --key C:/Private/public.pem
python GameTool/Scripts/Server/Deployment/Test-ServerDeployment.py --source GameData
```

Verify immediately before the first manual launch using the existing DS07D2 manager. No automatic launch/restart authorization. The inventory is an unsigned local baseline, not a binary authenticity proof. It includes config hashes; keep private. Runtime logs, journals and state will invalidate the exact inventory; do not regenerate it over a running installation. Use a fresh deployment for upgrades, and preserve/recover runtime state separately. No concurrent input mutation supported. Interrupted assembly can leave incomplete output; never use without successful verification. Temporary space includes a reconstructed client release. Only the selected release and its referenced blobs are copied. Existing strict DS07C configuration (loopback Gateway/Zone, Account HTTPS) is retained; no new TLS transport, no remote listener enablement. Real binaries, Windows ACLs, actual database/Redis shutdown and Zone registration remain untested. Test uses actual server GameData, synthetic binary/asset fixtures and a generated RSA key.
