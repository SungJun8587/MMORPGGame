"""Offline CLI diagnostics regression. Requires .NET 8 SDK; does not connect to MySQL."""
from pathlib import Path
import copy, json, shutil, subprocess, tempfile

ROOT = Path(__file__).resolve().parents[2]
PROJECT = ROOT / "GameTest/DatabaseProvisioner/DatabaseProvisioner.csproj"
PERSISTENCE = ROOT / "GameServer/Persistence"
CONFIG = ROOT / "GameServer/Config"

def load(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))

def main():
    with tempfile.TemporaryDirectory(prefix="cfg24hf1-") as tmp:
        tmp = Path(tmp)
        cfg = tmp / "Config"
        cfg.mkdir()
        pers = tmp / "Persistence"
        for folder in ("Schema", "AccountSchema", "ManagedGameSchema", "Provisioning"):
            shutil.copytree(PERSISTENCE / folder, pers / folder)
        infra = load(CONFIG / "Infrastructure.CFG19.example.json")
        topo = load(CONFIG / "ServerTopology.json")
        # Fixed sample topology references, not live user settings.
        topo = {"SchemaVersion":1, "Global":{"AccountDB":"AccountDB","Redis":"GlobalRedis"},
                "Groups":[{"GameDB":"GameDB01","Redis":"Group01Redis"},
                          {"GameDB":"GameDB02","Redis":"Group02Redis"}]}
        def write_config(obj):
            (cfg / "Infrastructure.json").write_text(json.dumps(obj), encoding="utf-8")
            (cfg / "ServerTopology.json").write_text(json.dumps(topo), encoding="utf-8")
        command = ["dotnet","run","--project",str(PROJECT),"-c","Release","--",
                   "--mode","Plan","--config",str(cfg),"--persistence",str(pers)]
        def run(code=None):
            completed = subprocess.run(command, capture_output=True, text=True, errors="replace")
            output = completed.stdout + completed.stderr
            if code is None:
                assert completed.returncode == 0 and "PLAN ONLY" in output, output
            else:
                assert completed.returncode != 0 and "["+code+"]" in output, output
            print("PASS", code or "valid plan")
        write_config(infra)
        run()
        for code,edit in (
            ("CFG-MYSQL-ROOT", lambda x: x["MySql"]["AccountDB"].update(User="root")),
            ("CFG-MYSQL-DUP-USER", lambda x: x["MySql"]["GameDB01"].update(User=x["MySql"]["AccountDB"]["User"])),
            ("CFG-REDIS-DUP", lambda x: x["Redis"]["Group01Redis"].update(Database=x["Redis"]["GlobalRedis"]["Database"])),
            ("CFG-FIELD", lambda x: x["MySql"]["AccountDB"].pop("PasswordEnv")),
        ):
            changed = copy.deepcopy(infra)
            edit(changed)
            write_config(changed)
            run(code)
        write_config(infra)
        migration = pers / "AccountSchema" / "001_account_identity.sql"
        original = migration.read_bytes()
        migration.write_bytes(original + b"\n-- test change\n")
        run("CFG-SQL-HASH")
        migration.unlink()
        run("CFG-SQL-FILE")
        migration.write_bytes(original)
        run()

if __name__ == "__main__":
    main()
