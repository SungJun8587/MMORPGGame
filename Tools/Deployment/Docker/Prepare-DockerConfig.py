"""Generate both Docker config sets into a new staging directory; no DB access."""
import argparse
import importlib.util
from pathlib import Path
import tempfile
import os

def load(name):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(name + '.py'))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module

def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--config', type=Path, required=True)
    p.add_argument('--scripts', type=Path, required=True)
    p.add_argument('--output', type=Path, required=True)
    a = p.parse_args()
    source, output = a.config.resolve(), a.output.resolve()
    if output.exists() or output.is_relative_to(source) or source.is_relative_to(output):
        p.error('Output must be a new directory outside source config')
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=output.parent) as tmp:
        stage = Path(tmp) / 'bundle'
        stage.mkdir()
        load('Prepare-DockerRuntime').prepare(source, stage / 'Config.DockerRuntime')
        load('Prepare-DockerCollectors').prepare(source, stage / 'Config.DockerCollectors', a.scripts)
        os.rename(stage, output)
    print('[PASS] Config bundle:', output)

if __name__ == '__main__':
    main()
