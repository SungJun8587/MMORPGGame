# DS02A/B — GameData root

Move GameServer/GameData to GameData at repository root (no data changes). Server launchers retain GameServer working directory; shipped configs use ../GameData. Default GameData path resolves local/deployed/ancestor folders; explicit paths are not searched. Viewer launchers pass root data explicitly; standalone viewer prefers executable-local data. Assets remain under GameViewer/Assets. Test fixtures remain in their original directories.

Apply patch to DS02 root after stopping servers and backing up data. Move GameServer/GameData manually before overlay; do not merge if root GameData already exists. Build and run on Windows before deployment. Historical docs may contain old paths.
