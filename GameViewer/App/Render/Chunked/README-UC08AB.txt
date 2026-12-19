UC08A + UC08B — GameViewer Landscape source adapter / LOD streaming bridge
=========================================================================

적용 기준: RQ04F1~RQ10F 및 Graphics 경로 이전, UC01~UC07J 적용 완료 상태.
CH/RQ/UC 이전 패치에 더하여 본 ZIP의 상대 경로대로 덮어쓰십시오.
Core 테스트 코드는 기존 Library/Core/Tests/Core.Tests.csproj의 SDK glob으로
자동 포함되며 별도 Chunked.Tests 프로젝트를 만들지 않습니다.
GameViewer/App의 신규 Render/Chunked/*.cs 역시 SDK glob으로 자동 포함됩니다.
기존 Graphics/Gfx 참조가 Core.Graphics.Gfx.csproj를 향하고 있어야 합니다.
Gfx의 기존 Chunked 프로젝트 참조를 통해 Chunked 타입을 참조합니다.
구형 GameViewer(8) ZIP에는 이전 Gfx 경로가 남아 있으므로 앞서 제공된
Graphics 경로 이전 패치 및 참조 수정 작업을 적용한 상태가 필요합니다.

UC08A
- CimgLodSet: finest -> coarsest 순의 CIMG 파일을 열고 정렬된 LOD 크기,
  청크 구조, 중복 경로를 검증. 실패 시 이미 열린 모든 파일을 닫음.
- LandscapeChunkCatalog: Landscape.json의 위치/크기/해상도/빈 청크를 사용.
  기존 1024px 청크 PNG와 정확히 크기가 맞는 LOD PNG를 읽을 수 있음.
  맞는 LOD가 없는 경우 전체 PNG를 해당 해상도로 축소. 일부 잘못된
  선택적 LOD 파일의 열기 오류는 원본 PNG로 폴백.
  PNG BGRA(PArgb) -> 위에서 아래 순의 premultiplied RGBA8로 변환.
  선택적으로 원래 지형 feather 처리를 작업 스레드 콜백으로 주입.
- CIMG 파일도 명시적으로 지정 가능. 상대 경로는 Landscape.json 폴더 기준.
  CIMG에 alpha 방식이 기록되지 않으므로 producer가 straight/premultiplied를
  명시해야 함. straight이면 premultiply. CIMG를 자동 생성하거나 기존 에셋을
  이동/삭제하지 않음. feather/색상 처리가 필요한 경우 CIMG 제작 시 반영.

UC08B
- LodStreamingSession: 기존 LodFrameCoordinator의 CPU 요청을 레벨별 실제
  ChunkLoader에 전달. 세션 내 모든 레벨에 공유 SemaphoreSlim 적용.
  기본 최대 실제 읽기 2개, 설정 범위 1~8개. 각 세션 별도 제한이므로
  여러 지형 레이어 전체의 단일 글로벌 제한은 다음 통합 단계에서 다룸.
- 모든 레벨의 요청 세대를 갱신하여 화면 밖 요청 취소.
  coarse 요청을 먼저 게시하되 레벨 간 절대 실행 순서를 보장하지 않음.
  LOD별 최소 1개 최대 크기 청크 수용 가능 CPU 예산을 사전 확인.
- StopAsync: CPU 작업 종료 요청 및 완료 Task, GL 호출 없음.
  완료된 후 원래 GL 스레드/컨텍스트에서 Dispose.
- LandscapeLodFrameBridge: 평면 ViewState -> region-local 픽셀 viewport,
  visible keys, EmptyChunks 제외, 확대축소 LOD hysteresis, 동일 월드 좌표
  화면 사각형 변환. 3D/잘못된 카메라 상태에서 기존 렌더러 사용(요청 일시정지).
- GpuGroundBatch.DrawResident: 기존 텍스처 이름 직접 제출/flush,
  Bitmap 재업로드 방지. 텍스처 이름은 콜백 중에만 유효.
- 실제 화면의 기본 경로는 변경하지 않음. 아래 조건을 충족하는 offscreen
  합성 패스에서 다음 단계에 연결해야 함.

호출 예 (기존 GL 컨텍스트가 현재 스레드에 활성 상태인 상황):
    var catalog = LandscapeChunkCatalog.OpenPng(layerDirectory, levelCount: 3);
    // CIMG 대안: LandscapeChunkCatalog.OpenCimg(layerDirectory,
    //     new[] { "Lod0.cimg", "Lod1.cimg", "Lod2.cimg" },
    //     pixelsArePremultiplied: false);
    var device = new GlChunkTextureDevice(3, 4 * 1024 * 1024);
    var pool = new ChunkTexturePool(device, 8, 128L * 1024 * 1024);
    var bridge = new LandscapeLodFrameBridge(catalog, pool, 96L * 1024 * 1024, 2);

    // 프레임: FBO와 premultiplied blending 설정, 배치 시작 이후
    bool complete = bridge.TryDraw(view, ChunkUploadBudget.Default, groundBatch);
    // false이면 FBO 전체를 폐기하고 기존 CPU/RQ 경로를 다시 그려야 함.
    // 일부를 그린 뒤 동일 화면에 다시 CPU 지형을 덧칠하면 안 됨.
    // true는 draw 제출 기준 coverage이며 화면 픽셀 완성/GPU 완료를 뜻하지 않음.

    // 존 변경: 렌더 스레드에서 시작 -> 다음 프레임에서 Task 완료 확인
    Task stop = bridge.StopAsync();
    // 완료 후 원래 GL 컨텍스트를 current로 만든 렌더 스레드에서 순서대로:
    stop.GetAwaiter().GetResult();
    bridge.Dispose();
    pool.Dispose();
    device.Dispose();
    catalog.Dispose();

위 예시는 통합용 API 호출 순서이며 현 MapScene/ZoneGl의 자동 호출은
아직 추가하지 않았습니다. GL 소실 후 대체 컨텍스트에서 Dispose를 호출하면
안 됩니다. 비동기 종료 완료 후 원래 컨텍스트에서 자원을 정리하십시오.
원래 컨텍스트가 이미 영구 삭제된 경우의 세션 abandon 경로는 후속 작업입니다.
현재 카메라 변환은 평면 지형용입니다. 3D 캐릭터/시작 화면/기존 3D 렌더링에는
변경이 없습니다. FBO 오프셋, 레이어 순서, 기존 feather/opacity occlusion,
CPU 폴백 원자성, 레이어 전체 예산 및 실제 화면 비교는 후속 통합 대상입니다.

검증 명령 (Windows, MMORPGGame 루트 PowerShell):
    dotnet build .\Library\Core\Graphics\Chunked\Core.Graphics.Chunked.csproj -c Release
    dotnet build .\Library\Core\Graphics\Gfx\Core.Graphics.Gfx.csproj -c Release
    dotnet test .\Library\Core\Tests\Core.Tests.csproj -c Release --filter "FullyQualifiedName~CimgLodSetTests|FullyQualifiedName~LodStreamingSessionTests"
    dotnet build .\GameViewer\App\GameViewer.App.csproj -c Release

추가 자동 테스트 6개:
- CIMG v2 읽기 및 7x5 경계 청크 크기/정렬 검증
- 잘못된 정렬/중복 파일 거절 및 실패 시 핸들 정리
- 실제 비동기 ChunkLoader -> coarse -> fine -> 정리
- LOD 간 공유 읽기 제한 및 일시정지/취소
- 잘못된 source 출력이 GPU에 도달하지 않음
- 단일 청크도 수용 불가한 CPU 예산 거절

환경 제약: 이번 작업 실행 환경에는 dotnet SDK와 Windows WGL/GDI+가 없어
실제 빌드/테스트 실행 및 OpenGL 화면 검증은 수행하지 못했습니다.
기존 라이브러리 및 RQ GameViewer 코드의 API 대조와 ZIP/UTF-8 BOM 검사를
수행했습니다. 위 Windows 검증 명령 결과에 따라 후속 수정이 필요할 수 있습니다.
