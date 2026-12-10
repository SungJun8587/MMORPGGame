# DS07B — Single Gateway configuration baseline

Run from repository root with Python 3.8+. Keep the input secrets JSON outside source control and deployment archives. Restrict its ACL before writing it. Required keys: accountDb, gatewayDb (actual MySQL connection strings), accountSecret, gatewayKey, zoneSecret (three distinct randomly generated secrets, at least 32 characters). Use a cryptographic generator such as Python secrets.token_hex(32). Do not use example passwords.

```
python Tools/Initialize-ServerConfig.py --output C:/Private/ServerConfig --secrets C:/Private/secrets.json --release <64-lowercase-hex-release-id>
python Tools/Verify-ServerConfig.py --root C:/Private/ServerConfig
python Tools/Test-ServerConfig.py
```

Output must not exist; parent must exist and be trusted. Generation reserves the directory exclusively and removes it on ordinary failure. An abrupt process termination can leave a partial directory; verify before use. Do not run against a live deployment. The generated files contain plaintext secrets because existing loaders require them; protect Windows ACLs manually, POSIX files use mode 0600. No runtime secret vault integration. The verifier checks the exact supported template baseline, not arbitrary customized configurations or database connectivity.

After verification, provision the generated files into the corresponding DS07A role directories while stopped, without overwriting existing files. Run each server with its own role directory as working directory. Gateway and Zone expect sibling GameData; Patch expects sibling PatchStore. Zone uses existing default gateway 127.0.0.1:7100 (empty ServerNode). Account HTTPS localhost:7443 needs a trusted certificate; Patch HTTP is loopback development only. Gateway production mode requires DS05 expected data versions in Features JSON before startup; DS07C will provision these. After adding them, the strict DS07B baseline verifier intentionally rejects the modified configuration. No Redis, multi-Gateway, world registry, or experimental ownership enabled by this baseline. Do not use it to replace an existing world configuration. No remote transport or actual server startup validation in this stage.
