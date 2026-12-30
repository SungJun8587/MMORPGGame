#!/usr/bin/env python3
"""Read-only checks for GameTool server script paths and retired Tools references."""
from __future__ import annotations
import argparse
import pathlib
import re
import sys
import unittest

SCRIPTS = pathlib.Path(__file__).resolve().parents[1]
SERVER = SCRIPTS / "Server"
REQUIRED = (
    "Process/AccountStack.json",
    "Process/Start-AccountStack.ps1",
    "Process/Stop-LocalGameProcesses.ps1",
    "Process/Start-TopologyStack.ps1",
    "Process/Stop-TopologyStack.ps1",
    "Process/Move-TopologyStackLayout.ps1",
    "Deployment/Publish-GameServer.ps1",
    "Deployment/Publish-AllGameServers.ps1",
    "Configuration/server_config_bundle.py",
    "Configuration/Initialize-ServerConfig.py",
    "Configuration/Verify-ServerConfig.py",
    "Data/server_data_bundle.py",
    "Deployment/server_deployment.py",
    "Process/game_server_supervisor.py",
)


def check_layout(server: pathlib.Path = SERVER) -> list[str]:
    problems = []
    for relative in REQUIRED:
        if not (server / relative).is_file():
            problems.append(f"Missing server dependency: {relative}")
    start = server / "Process/Start-AccountStack.ps1"
    if start.is_file():
        body = start.read_text(encoding="utf-8-sig")
        if re.search(r"Tools[/\\]AccountStack\.json", body, re.IGNORECASE):
            problems.append("Start-AccountStack.ps1 still uses retired Tools config")
        if not re.search(r"Join-Path\s+\$PSScriptRoot\s+['\"]AccountStack\.json['\"]", body):
            problems.append("Start-AccountStack.ps1 does not resolve local config")
    for name in ("Start-TopologyStack.ps1", "Stop-TopologyStack.ps1"):
        script = server / "Process" / name
        if script.is_file():
            body = script.read_text(encoding="utf-8-sig")
            if "Join-Path $PSScriptRoot '../../../..'" not in body or "Join-Path $repositoryRoot 'GameServer'" not in body:
                problems.append(f"{name} does not resolve GameServer from repository root")
    publish = server / "Deployment/Publish-AllGameServers.ps1"
    if publish.is_file() and "Join-Path $PSScriptRoot 'Publish-GameServer.ps1'" not in publish.read_text(encoding="utf-8-sig"):
        problems.append("Publish-AllGameServers.ps1 has unexpected single-server script reference")
    return problems


class LayoutTests(unittest.TestCase):
    def test_current_layout(self):
        self.assertEqual(check_layout(), [])

    def test_missing_config_detected(self):
        import tempfile
        with tempfile.TemporaryDirectory() as temp:
            root = pathlib.Path(temp)
            for relative in REQUIRED:
                if relative != "Process/AccountStack.json":
                    target = root / relative
                    target.parent.mkdir(parents=True, exist_ok=True)
                    source = SERVER / relative
                    target.write_bytes(source.read_bytes())
            self.assertIn("Missing server dependency: Process/AccountStack.json", check_layout(root))

    def test_legacy_fallback_detected(self):
        import tempfile
        with tempfile.TemporaryDirectory() as temp:
            root = pathlib.Path(temp)
            for relative in REQUIRED:
                target = root / relative
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes((SERVER / relative).read_bytes())
            target = root / "Process/Start-AccountStack.ps1"
            target.write_text(target.read_text(encoding="utf-8-sig") + "\n# Tools/AccountStack.json\n", encoding="utf-8")
            self.assertIn("Start-AccountStack.ps1 still uses retired Tools config", check_layout(root))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true", help="Check current server script layout")
    args = parser.parse_args()
    if args.check:
        problems = check_layout()
        for problem in problems:
            print("ERROR:", problem)
        if not problems:
            print("OK: Server script layout and retired Tools config references")
        sys.exit(1 if problems else 0)
    unittest.main(argv=[sys.argv[0]])
