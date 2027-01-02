"""Validate topology LogDB mappings, prepare isolated collector/relay configuration and DBA SQL.
No database connection, credentials or modifications to existing configuration.
"""
import argparse
import json
import os
import re
from pathlib import Path

NAME = re.compile(r"[A-Za-z][A-Za-z0-9_]{0,63}\Z")
ENV = re.compile(r"[A-Za-z_][A-Za-z0-9_]*\Z")

def require(ok, msg):
    if not ok: raise ValueError(msg)

def load(path):
    def unique(pairs):
        result = {}
        for k,v in pairs:
            require(k not in result, "Duplicate JSON property")
            result[k]=v
        return result
    return json.loads(path.read_text(encoding="utf-8-sig"),object_pairs_hook=unique)

COLLECTOR_DEFAULTS = dict(PollIntervalMs=2000, BatchSize=200, MaxEventSizeKB=64,
                          MaxFileSizeMB=256, UseBatchWrites=False,
                          RequireNumericProjection=False, ReportBatchMetrics=False)

def collector_settings(config, scopes):
    path = config / "LogServer.json"
    if not path.exists():
        return {scope: dict(COLLECTOR_DEFAULTS) for scope in scopes}
    obj = load(path)
    require(type(obj) is dict and set(obj) == {"SchemaVersion", "Defaults", "Instances"}
            and type(obj["SchemaVersion"]) is int and obj["SchemaVersion"] == 1,
            "Invalid LogServer configuration")
    defaults, instances = obj["Defaults"], obj["Instances"]
    require(type(defaults) is dict and type(instances) is dict and set(instances) <= set(scopes),
            "Invalid LogServer defaults or instance names")
    def merge(base, overrides):
        require(type(overrides) is dict and set(overrides) <= set(COLLECTOR_DEFAULTS),
                "Unknown or protected collector setting")
        result = dict(base, **overrides)
        for key, value in result.items():
            require(type(value) is type(COLLECTOR_DEFAULTS[key]), "Invalid collector setting type: " + key)
        for key, low, high in [("PollIntervalMs",250,60000),("BatchSize",1,1000),
                               ("MaxEventSizeKB",1,1024),("MaxFileSizeMB",1,4096)]:
            require(low <= result[key] <= high, "Invalid collector limit: " + key)
        require(result["BatchSize"] * result["MaxEventSizeKB"] <= 65536, "Collector batch too large")
        return result
    base = merge(COLLECTOR_DEFAULTS, defaults)
    return {scope: merge(base, instances.get(scope, {})) for scope in scopes}

def plan(config, audit_root, include_disabled=False):
    config=Path(config)
    root=Path(audit_root)
    require(root.is_absolute(), "Audit directory must be absolute")
    top=load(config/"ServerTopology.json")
    infra=load(config/"Infrastructure.json")
    require(top["SchemaVersion"]==1 and infra["SchemaVersion"]==1,"Unsupported topology schema")
    logtop = {"GlobalLogDB": top["Global"]["LogDB"],
              "Groups": {str(g["GroupId"]): g["LogDB"] for g in top["Groups"]}}
    legacy = config / "LogServerTopology.json"
    if legacy.exists():
        old = load(legacy)
        require(old == dict(SchemaVersion=1, **logtop), "Legacy LogServer topology mismatch")
    dbs=infra["MySql"]
    aliases=set()
    targets=set()
    def database(ref):
        require(isinstance(ref,str) and ref in dbs,"Unknown DB reference")
        d=dbs[ref]
        require(isinstance(d["Host"],str) and bool(d["Host"].strip()) and type(d["Port"]) is int and 1<=d["Port"]<=65535,"Invalid DB host/port")
        require(NAME.fullmatch(d["Database"]) and NAME.fullmatch(d["User"]) and ENV.fullmatch(d["PasswordEnv"]),"Invalid DB name/user/env")
        return d
    def reserve(ref):
        d=database(ref)
        target=(d["Host"].casefold(),d["Port"],d["Database"].casefold())
        # Reject same database name even on another host, to guard host aliases and mistaken credentials.
        require(ref not in aliases and d["Database"].casefold() not in targets,"DB role collision")
        aliases.add(ref);targets.add(d["Database"].casefold())
        return d
    require(top["Global"]["GlobalDB"] in infra["MySql"],"Account DB reference outside infrastructure")
    require(reserve(top["Global"]["GlobalDB"])["Database"]=="GlobalDB","GlobalDB name mismatch")
    groups=top["Groups"]; ids=set()
    for g in groups:
        gid=g["GroupId"]
        require(type(gid) is int and 0<gid<=2147483647 and gid not in ids,"Invalid/duplicate group")
        require(type(g["Enabled"]) is bool,"Invalid group state")
        require(g["GameDB"] in infra["MySql"],"Game DB reference outside infrastructure")
        ids.add(gid);require(reserve(g["GameDB"])["Database"]==f"GameDB{gid:02d}","GameDB name mismatch")
    require(set(logtop["Groups"])=={str(gid) for gid in ids},"LogDB group mapping mismatch")
    settings=collector_settings(config, ["Global"]+[f"Group{gid:02d}" for gid in ids])
    entries=[]
    for gid,ref,game,enabled in [(0,logtop["GlobalLogDB"],None,True)]+[
            (g["GroupId"],logtop["Groups"][str(g["GroupId"])],g["GameDB"],g["Enabled"]) for g in groups]:
        require(ref in dbs,"LogDB reference outside infrastructure")
        log=reserve(ref)
        require(log["Database"]==("GlobalLogDB" if gid==0 else f"LogDB{gid:02d}"),"LogDB name mismatch")
        if not enabled and not include_disabled: continue
        suffix="Global" if gid==0 else f"Group{gid:02d}"
        scope="Global" if gid==0 else "Group"
        collector=dict(Scope=scope,GroupId=gid,Directory=str(root),ConnectionStringEnvironment=f"MMORPG_LOGDB_{suffix.upper()}_CONNECTION",
                       ExpectedDatabase=log["Database"],**settings[suffix])
        entry=dict(scope=suffix,enabled=enabled,log_database=log["Database"],log_host=log["Host"],log_port=log["Port"],
                   collector=collector,relay=None)
        if game:
            gd=database(game)
            entry.update(game_database=gd["Database"],game_host=gd["Host"],game_port=gd["Port"],
                         relay=dict(GroupId=gid,Directory=str(root),ConnectionStringEnvironment=f"MMORPG_RELAY_{suffix.upper()}_CONNECTION",
                                    ExpectedDatabase=gd["Database"],BatchSize=100,PollIntervalMs=2000))
        entries.append(entry)
    return entries

def write_plan(entries,dest):
    dest=Path(dest).absolute();dest.mkdir(parents=False,exist_ok=False)
    (dest/"RunState").mkdir()
    # No passwords or connection strings; database endpoints and names are not credentials.
    def write(name,obj):
        (dest/name).write_text(json.dumps(obj,ensure_ascii=False,indent=2)+"\n",encoding="utf-8")
    for e in entries:
        scope=e["scope"]; gid=e["collector"]["GroupId"]
        e["collector"]["StopFile"]=str(dest/"RunState"/f"LogServer.{scope}.stop")
        write(f"LogServer.{scope}.json",e["collector"])
        if e["relay"]:
            e["relay"]["StopFile"]=str(dest/"RunState"/f"LogRelay.{scope}.stop")
            write(f"LogRelay.{scope}.json",e["relay"])
        # No executable schema SQL in the plan; DatabaseMigrator owns it.
        (dest/f"LogDB.{scope}.sql.txt").write_text(
            f"-- Host: {e['log_host']}:{e['log_port']} / {e['log_database']}\n"
            f"-- DBA connection env: MMORPG_LOGDB_{scope.upper()}_DBA_CONNECTION\n"
            "-- Stop all writers, back up and run DatabaseMigrator from the project root.\n"
            f"-- dotnet DatabaseMigrator/Bin/Release/DatabaseMigrator.dll --create-logdb \"{dest / f'LogServer.{scope}.json'}\" --apply --offline --server-root \"<GameServer>\"\n"
            f"-- dotnet DatabaseMigrator/Bin/Release/DatabaseMigrator.dll --provision-logdb \"{dest / f'LogServer.{scope}.json'}\" --apply --offline --server-root \"<GameServer>\"\n"
            f"-- dotnet DatabaseMigrator/Bin/Release/DatabaseMigrator.dll --validate-logdb \"{dest / f'LogServer.{scope}.json'}\" --server-root \"<GameServer>\"\n"
            "-- Schema source: DatabaseMigrator/Schema/Log. Existing data is not reset.\n",encoding="utf-8")
        if e["relay"]:
            (dest/f"GameDB.Outbox.{scope}.sql.txt").write_text(
                f"-- Host: {e['game_host']}:{e['game_port']}\nUSE `{e['game_database']}`;\n"
                "-- Verify exact group DB, stop writers, back up, then run Persistence/Operations/EL12_EconomyOutbox.sql.\n"
                f"INSERT INTO economy_audit_scope VALUES(1,{gid},1);\nSELECT * FROM economy_audit_scope;\n",encoding="utf-8")

    write("LogServer.Plan.json",entries)

if __name__=="__main__":
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("--config",required=True,type=Path);p.add_argument("--audit-root",required=True)
    p.add_argument("--output",type=Path);p.add_argument("--include-disabled",action="store_true")
    args=p.parse_args()
    entries=plan(args.config,args.audit_root,args.include_disabled)
    if args.output:write_plan(entries,args.output)
    print(json.dumps(entries,ensure_ascii=False,indent=2))
