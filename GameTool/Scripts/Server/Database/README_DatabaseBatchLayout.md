# Database batch layout

K:\GitHub\MMORPGGame 기준으로 아래 네 배치 파일은 루트에서 GameTool\Scripts\Server\Database로 이동한다.
- Initialize-Database.bat
- Validate-Database.bat
- Update-DatabaseSchema.bat
- Set-DatabasePasswords.bat

새 BAT들은 같은 폴더에 있는 PS1을 %~dp0 기준으로 실행하며 인수를 전달한다. Set-DatabasePasswords.bat는 -NoExit로 현재 인증 환경을 해당 PowerShell 자식 세션에 보존한다. 그 세션의 작업 디렉터리는 Database이다.

## 적용
1. 패치 ZIP을 MMORPGGame 루트에 상대 경로대로 풀기.
2. 루트에서 이전 스크립트의 기본 계획을 실행한다.
   powershell -NoProfile -ExecutionPolicy Bypass -File .\GameTool\Scripts\Server\Database\Move-DatabaseBatchLayout.ps1
3. 출력 확인 후:
   powershell -NoProfile -ExecutionPolicy Bypass -File .\GameTool\Scripts\Server\Database\Move-DatabaseBatchLayout.ps1 -Apply

기존 4개 루트 BAT의 원본 SHA-256은 첨부 MMORPGGame.zip과 일치해야 한다. 새 위치의 BAT도 패치 원본과 일치해야 한다.
원본은 Tools\Backup\DatabaseBatchLayout\<timestamp_id> 폴더 아래 .bat.bak 파일로 이동하며 삭제하지 않는다.
이미 없는 원본은 건너뛴다. 파일이 수정되었으면 자동 이동을 중지하고 수동 확인이 필요하다. ZIP 덮어쓰기만으로는 기존 루트 BAT가 제거되지 않는다.

## 실행
루트에서:
    .\GameTool\Scripts\Server\Database\Set-DatabasePasswords.bat
이 BAT가 연 PowerShell은 Database 디렉터리에 있다:
    .\Validate-Database.bat
    .\Update-DatabaseSchema.bat
기존 DB에는 Initialize를 다시 실행하지 않는다. 업데이트 적용은 해당 DB 패치 문서의 백업/정상정지 조건을 따른다.

## 루트 BAT 압축
    .\Tools\Compress\Compress-BatchFiles.bat
루트 바로 아래의 .bat 파일만 (하위 폴더 및 SharedPackages.props 제외) Tools\Compress\MMORPGGame-BatchFiles(yyyyMMdd-HHmmss).zip에 저장한다.
첨부된 루트 스냅샷 28개에서 DB BAT 네 개가 이동하면 24개를 예상한다. 실제 파일 수에 따라 달라진다.
기존 Compress-Source.ps1에 선택적 -RootFilesOnly/-IncludeExtensions/-ArchiveNamePrefix를 추가했다. 기존 일반 폴더 압축의 기본 동작은 유지된다.

## Invoke-DatabaseProvisioning.ps1
공통 실행 엔진(파라미터 및 경로 조립, Plan/Validate/Initialize/Update/Audit/CopyAccounts 모드, Apply/Offline 검증, DatabaseMigrator Release 실행 파일, 종료 코드 전달).
Initialize/Update/Validate PS1, GameTool DatabaseDiagnosticsDialog, Start-TopologyStack.ps1이 참조한다. 삭제하면 이 작업들이 실패하므로 유지한다. DBM04부터 자동 빌드하지 않고 Release 실행 파일만 호출한다.

현재 Windows PowerShell/cmd 환경이 없어 실행 테스트는 수행하지 못했다. 원본/목적지 해시, BAT 대상 경로, ZIP 상대 경로, 압축 필터 설정을 정적 검증했다.

## DBM04
먼저 Build-DatabaseMigrator.bat를 실행한다. 이후 Get-DatabaseStatus.bat, Get-DatabaseHistory.bat로 읽기 전용 조회 가능. 기존 초기화/업데이트/검증 BAT와 서버 preflight도 동일 실행 파일을 사용한다. 소스 수정 후 반드시 다시 빌드한다.
