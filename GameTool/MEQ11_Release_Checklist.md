# MEQ11 Release verification

1. Apply the cumulative patch at the directory containing GameTool.
2. Run Build_GameTool_Release.bat with .NET 8 SDK and both referenced projects present.
3. Run Run_GameTool_Release.bat. Select GameData and reopen to check persistence.
4. Work on a COPY of GameData: test tile/object/spawn edits, undo/redo, save and reopen.
5. Test recovery after an unsaved change and 60 seconds; test damaged originals only on copies.
6. Validate and export JSON/Excel into a test destination; compare with ZoneServer and GameViewer.
7. Export multiple worldmap PNGs via BAT and inspect exit codes and logs.
8. Check OpenGL rendering, zoom, pan and resource use on Windows.

Unhandled startup/runtime exceptions reaching Main are logged under %LOCALAPPDATA%/GameTool/Logs. Successful runs do not create error logs. Handled errors may only appear in the UI or console. Last valid GameData root is stored in %LOCALAPPDATA%/GameTool/LastGameData.txt.
