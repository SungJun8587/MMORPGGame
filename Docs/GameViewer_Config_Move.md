# GameViewer 실행 프로필 Config 통합 및 엔진 설정 검토

기준: GameViewer(20261221-091323).zip / GameTool(20261221-091345).zip.

## 적용 순서
1. Git 백업/커밋 후 통합 패치 ZIP을 MMORPGGame 루트에 덮어쓰기. GameTool Scripts 전체 ZIP은 선택 사항이며, 기존 Scripts를 지우지 말고 같은 루트에 덮어쓴다.
2. GameViewer.json 및 GameViewer.Direct.json의 개인 수정값이 있다면 기존 루트 파일과 Config 사본을 비교한다. 그대로 이동하려면 기존 파일 내용을 Config의 동명 파일에 복사한다 (이번 패치는 제출 ZIP의 값을 그대로 복사).
3. 프로젝트 루트에서 사전 검사:

```powershell
python .\GameTool\Scripts\Migration\Cleanup\Complete-GameViewerConfigMove.py --root .
```

4. 두 루트 파일과 Config 사본이 바이트 단위로 동일하다는 검사 통과 후만 제거한다.

```powershell
python .\GameTool\Scripts\Migration\Cleanup\Complete-GameViewerConfigMove.py --root . --apply
```

5. 이전 Bin 출력의 루트 프로필은 기존 빌드 산출물로 남을 수 있다. 필요하면 사용자 설정 백업 후 새 출력에 빌드한다. 자동으로 Bin/Assets를 삭제하지 않는다. Windows 빌드:

```powershell
dotnet build .\GameViewer\GameViewer.sln -c Release
python .\GameTool\Scripts\Tool\Tests\Test-GameViewerConfigMove.py
```

## 새 구조
- GameViewer/Config/EngineSettings.json (기존 그대로)
- GameViewer/Config/GameViewer.json (기본 실행)
- GameViewer/Config/GameViewer.Direct.json (개발 테스트 실행)

기본 프로필 자동 선택은 실행 파일과 동일한 위치의 Config/GameViewer.json이다. 파일이 없으면 기존과 같이 코드 기본값, 명시한 --config 파일이 있으면 해당 파일, 마지막으로 CLI 값이 덮어쓴다. 도움말/덤프는 기본 파일을 로딩하지 않는다. 명시한 경로가 실제로 존재하면 원래 의미대로 사용한다. 없는 경로 중 두 표준 이름(파일명 단독 또는 Config/파일명)만 실행 위치 Config로 호환 처리한다; 임의의 사용자 파일 경로는 변경하지 않는다.

빌드 출력 Bin/Debug 및 Bin/Release의 Config에는 세 파일이 복사된다. 기존 배포에서는 Direct가 포함되지 않았으므로 public publish에서 제외 상태를 유지한다. GameViewer 기본 및 EngineSettings는 Config로 publish하고 검증한다. 개발 환경에서 Direct 실행 예:

```powershell
.\GameViewer\Bin\Release\GameViewer.App.exe --config Config\GameViewer.Direct.json
```

기존 바로가기에서 루트에 없는 GameViewer.Direct.json 이름만 제공해도 호환되지만, 경로를 새 Config 위치로 변경하는 것을 권장한다. 현재 ZIP에 포함되지 않은 GameServer·Library 및 외부 배치에서 옛 경로를 직접 사용한다면 수정 필요.

## 필드 비교
두 프로필은 19개 최상위 필드 중 Auto만 다르다 (기본 true, Direct false). 현재 EngineSettings.json에 동일 필드 이름이 없고 EngineSettings.cs에도 동일한 프로필 필드가 없다. 두 프로필의 모든 필드는 그대로 둔다.

| 프로필 필드 | 값 | 판정 |
|---|---|---|
| Host, Port, CharId, MultiInstance, UseAccount | 127.0.0.1, 7000, 900001, true, false | 네트워크/계정/세션; 유지 |
| ZoneId, HeroId, DataDir | 1, 1, GameData | 실행 프로필; 유지 |
| Auto, AdminTool, SkipHeroSelect | true 혹은 false, false, false | 시작 동작; 유지 |
| PixelsPerUnit | 24 | 일부 기능이 겹침: GameCanvas.StartSession는 Zone1 맵 진입에서 저장된 배율 또는 EngineConfig.Current.Camera.Zone1InitialScale(코드 기본 7.8)을 사용. 초기 일반 배율/다른 존/데모 등은 여전히 cfg.PixelsPerUnit 사용. WorldDefaultScale(기본 14.4)은 현재 선언만 있고 소비 코드 없음. 둘 다 EngineSettings.json 파일에는 명시되지 않음. |
| Renderer | gdi | GDI/Skia 경로 선택 및 GL 게이트에서 사용; 엔진 Graphics 플래그와 역할 다름 |
| EntityScale | 1.45 | StartupLoader -> AssetSprites.SizeFactor (스프라이트 전반). Zone1Hero/Pet/NpcMultiplier와 범위 다름 |
| WindowWidth, WindowHeight | 1490, 814 | MainForm.ClientSize 설정. EngineSettings.WindowLayout은 게임 내부 창 위치, 고정 등; 대체 아님 |
| ConnectTimeoutMs, MoveIntervalMs | 3000, 120 | ViewerSession 네트워크 타이밍; 유지 |
| Servers | 로컬 서버 127.0.0.1:7000 | 서버 선택 목록; 유지 |

EngineSettings.json 바이트 변경 없음. 향후 원한다면 PixelsPerUnit, Renderer, EntityScale, WindowWidth, WindowHeight를 엔진에 명시적으로 이전하는 별도 작업을 검토한다. 이번 작업에서는 사용자 요청의 '옮긴 필드가 있는지 검토'만 수행하고 값의 소유권/카메라/렌더링 동작을 바꾸지 않았다. 단순 필드 삭제는 동작을 변경할 수 있다.

## 검증
- 기존 두 프로필과 이동본 SHA-256 동일; EngineSettings 이전과 동일.
- 실제 최신 ZIP 복제본에서 미리보기, 삭제, 재실행 성공.
- 안전 삭제 단위 테스트 6/6 (변경·미복사·구형 프로젝트·링크 차단 포함).
- C# 프로젝트 XML, 복사/배포 선언, 기본 경로 및 CLI 덮어쓰기 순서 정적 검사, Python 파일 51개 문법 검사 통과.
- .NET SDK와 PowerShell이 이 작업 환경에 없으므로 Windows 실제 빌드/배포/실행은 미검증. 최신 GameViewer ZIP에 Assets가 없어 게임 실행도 수행하지 못함.
