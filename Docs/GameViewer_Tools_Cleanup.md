# GameViewer Tools 정리 (2026-12-21)

## 기준 및 범위
- GameViewer(20261221-085746).zip / GameTool(20261221-085558).zip 기준.
- 대상은 **GameViewer/Tools** 하나뿐. MMORPGGame 루트의 Tools, GameServer 및 Library는 삭제하지 않음.
- GameViewer의 런타임 Assets, Config, 게임 로직은 바꾸지 않음.
- Windows에서 적용 전 Visual Studio 및 게임 클라이언트를 종료하고 Git 작업 트리를 백업/커밋할 것.

## 적용 순서 (PowerShell)
1. 통합 패치 ZIP을 MMORPGGame 루트에 덮어쓰기. Scripts 전체 ZIP은 선택 사항이며 같은 루트에 덮어쓰기만 한다. 기존 Scripts를 통째 삭제하지 않는다.
2. 원본 백업 ZIP은 프로젝트 밖에 보관한다. 실제 로컬 정리 시에도 별도 백업을 생성한다.
3. MMORPGGame 루트에서 실행:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\GameTool\Scripts\Migration\Cleanup\Remove-GameViewerTools.ps1
```

4. PASS 확인 후 실제 적용. BackupDirectory를 프로젝트 외부의 원하는 폴더로 지정:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\GameTool\Scripts\Migration\Cleanup\Remove-GameViewerTools.ps1 -Apply -BackupDirectory "K:\MMORPGGame_Backup"
```

Python 3.11 이상 필요 (기존 이미지 감사의 hashlib.file_digest). -WhatIf는 PowerShell의 ShouldProcess로 변경 미실행. Python CLI를 직접 사용해도 동일하게 기본은 preview이고 --apply --backup-dir 지정시에만 진행.
- 예기치 않은/변경된 원본, 실제 호출 경로, 링크/정션, 읽을 수 없는 소스, 누락된 이전 스크립트가 있으면 정리 중단. obj/bin/__pycache__ 내용 변경은 허용하되 실제 ZIP에는 포함한다.
- 사전 검사에서 PASS라도 동적 경로를 전부 해석한 것은 아니다. 프로젝트 전체 소스·빌드·설정 파일의 리터럴 검사이며 문서, 주석, 생성물 및 백업은 제외.
- 실제 적용은 ZIP의 CRC 및 각 파일 SHA-256 검증과 원본 재검사를 한 뒤 해당 폴더만 제거.
- 삭제 후 재실행은 다른 파일을 제거하지 않으며 폴더 없음 PASS를 반환.
- 만약 실행이 차단되면 출력된 파일을 검토한 뒤 먼저 충돌을 해결한다. 보호를 우회하지 않는다.

## 검증
```powershell
python .\GameTool\Scripts\Tool\Tests\Test-GameViewerToolsCleanup.py
dotnet build .\GameViewer\GameViewer.sln -c Release
dotnet build .\GameTool\GameTool.sln -c Release
powershell -NoProfile -ExecutionPolicy Bypass -File .\GameTool\Scripts\Tool\Tests\Test-GameToolOperations.ps1 -RepositoryRoot (Get-Location).Path
```
게임 실행 후 최초 3D 배경, 캐릭터 선택 3D 목록, Zone1 입장 및 이동, 로그 확인.

## 이전 및 분류
| 기존 파일 | 처리 |
| --- | --- |
| Analyze-Performance.py | GameTool/Scripts/Client/Diagnostics/로 이전; 기존 프레임 UI에 없는 가중 FPS·LANDSCAPE 피크·stall 집계 CLI 유지 |
| Audit-AssetReferences.py | Client/Assets/Audit/로 이전, 보고서 경로 조정 |
| Audit-TileAssets.py | 동일, 실제 타일 사용량·미정의 키 검사 |
| Audit-UnusedLandscape.py | 동일, 검사 전용 (이전 quarantine/restore 옵션은 폐기; 원본은 백업에 있음) |
| Audit-LegacyCatalogs.py | 동일, 이전된 Audit-UnusedLandscape.py의 Tree 도우미 사용 |
| Audit-Landscape.py | 구형 ZIP 형식 검사; 원본 백업에 보관 |
| Manage-WheelAssets.py / WheelAssetPlan.json | 특정 물레방아 전용 일회성 계획; 보관 |
| prune_assets.py / Clean/Restore/Preview/Audit*.bat | 구형/하드코딩된 관리 도구; 보관 (현행 자산 관리자와 상세 감사 사용) |
| pack_atlas.py / build_sheet_atlas.py / sheet_atlas_manifest.py | 구형 포맷·원본 이미지 전용 제작 도구; 백업 보관. 런타임 아틀라스를 변경하지 않음 |
| RenderSnapshot 및 monster_gl_check | 개발 진단용 프로젝트; 솔루션 참조 제거 후 백업 보관 |
| Apply-CH06C.py 및 모든 render/make/bake/extract 등 스크립트 | 특정 제작/마이그레이션용; 백업 보관 |
| atlas_source, hud_source, npc_source, ui_source, monsters_source.jpg | 원본을 ZIP에 보존 |
| Design, Reports, obj, __pycache__ 등 | 백업 후 active tree에서 제거 |

## GameTool UI
'맵·아틀라스 정리 검사'에서 신규 상세 감사 4개를 선택 가능. 경관 이미지 참조/타일 사용량/미참조 경관 후보/구형 경관 카탈로그.
기존 맵/아틀라스 정리, 빌드 캐시 검사, 전체 서버 배포 스크립트 상대 경로도 최신 Scripts 계층에 맞춘다.
보고서: GameTool/Reports/Client/Assets/*.json (GameViewer에는 생성하지 않음).
검사는 참조 후보를 보고할 뿐 삭제를 승인하지 않는다. 이미지 참조 검사는 현재 PNG 기반 LANDSCAPE 및 LOD 규격에 한정한다.

CLI 예:
```powershell
python .\GameTool\Scripts\Client\Diagnostics\Analyze-Performance.py "C:\logs\frame.log"
python .\GameTool\Scripts\Client\Assets\Audit\Audit-AssetReferences.py --root .
```

## 복구
정리 실행 시 생성된 백업 ZIP에서 GameViewer/Tools/ 상대 경로를 원래 위치에 복구할 수 있다. RenderSnapshot 프로젝트까지 되살릴 경우 적용 전 Git commit 또는 원본 GameViewer ZIP의 GameViewer.sln도 복구해야 한다. 통합 패치 전체를 롤백하려면 적용 전 커밋 사용. 정리 스크립트는 백업 ZIP을 자동 삭제하지 않는다.

## 검증 결과
- 원본 ZIP 무결성 통과. 99 Tools 파일; 15,385,050 bytes.
- 실제 복제본에서 사전 검사, ZIP 백업·해시 검증 후 제거, 재실행 PASS.
- 9개 단위 테스트 통과 (미리보기, 실제 제거/재실행, 변경/추가 파일 차단, 솔루션/외부 참조 차단, 이전 누락, 내부 백업 차단, 심볼릭 링크 차단).
- 런타임 Assets 1,299개 SHA-256 동일; 클라이언트 C# 변경은 주석만. 솔루션 1개 프로젝트와 4개 설정 줄 제거.
- 실제 GameViewer Assets 이미지 참조 검사: 42 regions, 896 images, 누락 PNG/LOD 0, 오류 0. 미참조 경관 검사 실행 성공.
- 성능 분석: 합성 데이터 검증 완료. 타일 및 구형 카탈로그: 작은 유효 GameData 테스트 데이터로 검증. 실제 GameData가 없는 복제 환경에서는 해당 검사 전체 검증 불가.
- 이 환경에는 Windows .NET SDK와 PowerShell이 없으므로 실제 빌드·게임 실행 및 PS 래퍼 실행은 미검증. GameServer/Library의 실제 최신 로컬 참조는 정리 스크립트로 검사 필요.
