# CFG37 HF4
Extract at repository root. New Local BATs resolve repository root independently of current directory. Stop-LocalStack waits for exit by default; do not pass -WaitForExit again. Start-Local still builds and launches client. Existing Collect and Docker scripts unchanged.

Run `py -3 Tools/Deployment/Complete-CFG37-HF4.py` for preview, then `--apply` only after checking references and stopping local game processes. The script backs up exact original files before deletion. Historical migration scripts in GameTool are excluded from reference scan and must not be rerun. External shortcuts, dynamic references and docs are not scanned. Restore removed files from HF4-Backup if needed.
