"""DS03: project reviewed public fields into a fresh directory (Python 3.8+)."""
import argparse
import json
import pathlib
import shutil
import tempfile
import sys
sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1] / "Manifest"))
from manage_game_data_manifest import write_manifest


def unique(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("Duplicate JSON key: " + key)
        result[key] = value
    return result


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"), object_pairs_hook=unique,
                      parse_constant=lambda x: (_ for _ in ()).throw(ValueError(x)))


def project(value, schema):
    if schema == "scalar":
        if isinstance(value, (dict, list)):
            raise ValueError("Expected scalar")
        return value
    if isinstance(schema, dict):
        if not isinstance(value, dict):
            raise ValueError("Expected object")
        return {k: project(value[k], s) for k, s in schema.items() if k in value}
    if not isinstance(value, list):
        raise ValueError("Expected array")
    if not schema:
        if value:
            raise ValueError("New array structure requires policy review")
        return []
    return [project(v, schema[0]) for v in value]


def export(source, output, policy):
    source, output = source.resolve(), output.resolve()
    if output == source or source in output.parents or output in source.parents:
        raise ValueError("Source and output must be separate")
    if output.exists():
        raise ValueError("Output must not exist: " + str(output))
    output.parent.mkdir(parents=True, exist_ok=True)
    stage = pathlib.Path(tempfile.mkdtemp(prefix="client-data-", dir=output.parent))
    try:
        def write(name, value):
            path = stage / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(json.dumps(value, ensure_ascii=False, indent=2, allow_nan=False) + "\n", encoding="utf-8")
        for name, rule in policy["tables"].items():
            path = source / (name + ".json")
            if not path.is_file():
                if rule["required"]:
                    raise ValueError("Missing required table: " + name)
                continue
            value = read(path)
            fields = {k: "scalar" for k in rule["fields"]}
            if rule.get("object"):
                result = project(value, fields)
            else:
                result = {name: project(value[name], [fields])}
            write(path.name, result)
        for name, schema in policy["maps"].items():
            value = read(source / "Maps" / name)
            result = project(value, schema)
            # Map changes must be reviewed, not silently lose terrain/templates.
            if result != value:
                raise ValueError("Unreviewed map structure: " + name)
            write("Maps/" + name, result)
        write_manifest(stage, "client")
        stage.rename(output)
    finally:
        if stage.exists():
            shutil.rmtree(stage)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--source", required=True, type=pathlib.Path)
    parser.add_argument("--output", required=True, type=pathlib.Path)
    args = parser.parse_args()
    export(args.source, args.output, read(pathlib.Path(__file__).with_name("ClientDataPolicy.json")))
