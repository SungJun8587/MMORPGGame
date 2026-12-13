# ZR21M-N
Close GameTool and GameViewer before deployment. Run collision audit separately first. This tool only replaces ZR02VisualRoad, not collision data or RoadPaths.json.

Apply: `DeployRoads.bat apply "GeneratedRoads_folder_absolute_path" --confirm`

Restore: `DeployRoads.bat restore "RoadBackups_folder_absolute_path\backup_id" --confirm`

Every restore also backs up the current version. Source and target must have identical Landscape.json values and complete RGBA PNG/LOD sets. A lock prevents concurrent tool deployments. If power is lost during directory renames, inspect .road-old-* and .road-stage-* in the Ground folder before manually recovering; do not remove the lock until no deployment is running. Keep the matching design draft separately. No automatic collision clearance or live reload.
