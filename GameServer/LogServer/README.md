# EL05–EL07 — 독립 LogServer / LogDB / 파일 수집

> EL12~EL14의 순변동 Outbox, 그룹 계획, 게시 및 실행 절차는 EL12_EL14_설치_및_검증.md 참조.

> EL14부터 LogDB 생성 및 모든 스키마 변경은 DatabaseMigrator에서 실행합니다. DatabaseMigrator/LogDb/README.md 참조. 상세 절차와 호환성은 EL08_EL11_설치_및_검증.md 참조.

## 구성

- Global 프로세스: AccountServer가 기록한 Global 폴더의 Account/Auth 이벤트.
- Group 프로세스: 해당 GroupNN의 GatewayServer/ZoneServer 이벤트. 채널은 같은 그룹 LogDB를 공유한다.
- 기존 Gateway의 로컬 인증 이벤트는 기존 생산자 배치에 따라 그룹 DB에 남긴다. 계정 DB로 재분배하지 않는다.
- 기존 LG14 일반 로그(DEBUG/INFO/ERROR), 프레임/빌드 로그, 인증/세션/토폴로지 코드는 변경하지 않는다.
- Currency 이벤트 저장 컬럼 및 인덱스는 준비되어 있으나 실제 재화 생산자 및 트랜잭션 outbox는 후속 작업이다.

## 설치 (MySQL 8.0.19, .NET 8)

1. 기존 MMORPGGame 루트에서 이 패치를 적용한다. 기존 SharedPackages.props의 MySqlConnectorVersion을 사용한다.
2. DBA는 전용 GlobalLogDB, Group01LogDB 등 각 LogDB를 생성한다. 기존 AccountDB/GameDB에는 SQL을 실행하지 않는다.
3. DatabaseMigrator에서 해당 그룹의 --create-logdb(신규 DB만), --provision-logdb, --validate-logdb를 필요한 순서로 실행한다. 기존 그룹 식별값 및 데이터는 변경하지 않는다. DB 계정 및 권한은 별도 DBA 관리.
4. 수집 계정 최소 권한: log_scope SELECT, log_file_checkpoints SELECT/INSERT/UPDATE, log_events SELECT/INSERT/UPDATE (중복 키 no-op UPDATE용). DBA DDL 권한은 수집 계정에 주지 않는다. DB 연결 암호는 JSON에 저장하지 않고 실행 환경 변수로 전달한다.
5. 생산자의 ServerDefaults.json EventLogging.Directory와 수집기의 Directory를 동일한 실제 절대 경로로 지정한다. 기본 상대 경로 AuditLogs는 각 실행 파일의 AppContext.BaseDirectory 기준이다. 별도 배포 폴더에 있는 경우 반드시 공통 경로/읽기 전용 마운트를 설정한다. 폴더 접근은 생산자에게 쓰기, 수집기에 읽기만 허용한다. 원격 공유는 파일 seal/내구성 의미를 보존하는 신뢰된 방식으로 제공한다.
6. 루트에서 PowerShell 예시:

```powershell
dotnet build GameServer/LogServer/Game.LogServer.csproj -c Release
# 운영 환경의 보안 저장소에서 환경 변수 주입 (실제 암호를 명령 기록에 남기지 않는다)
dotnet GameServer/Bin/Release/Game.LogServer.dll --config GameServer/Config/LogServer.Global.json
# 별도 콘솔:
dotnet GameServer/Bin/Release/Game.LogServer.dll --config GameServer/Config/LogServer.Group01.json
```

`--once`를 마지막에 붙이면 1회 수집 후 종료한다(파일 실패 1 / 정상 0 / 잘못된 CLI 2). 해당 스코프 폴더가 아직 없으면 대기 상태로 취급한다. Ctrl+C는 취소 가능한 DB I/O와 스캔을 종료한다. 시작 시 연결/DB identity/schema 오류는 종료하며 운영 프로세스 관리자가 재시작해야 한다. 실행 중 파일별 장애는 다음 스캔에 재시도한다.

## 내구성 및 수집 보안

- 완료 .jsonl만 고정 계층에서 발견한다. .writing, .quarantine, .recovering 등은 읽지 않는다. 기존 EL04 복구가 정상적으로 seal한 파일은 일반 완료 파일로 처리한다.
- 파일의 scope, role, channel, zone, instance, run, category와 모든 레코드의 일치 여부 및 이벤트 모델 Validate() 검사. 버전 1만 수집하고 사전에 정의되지 않은 JSON 필드는 거부한다. 레코드 크기, 파일 크기, 배치 메모리 상한 적용.
- 파일 상대 경로 SHA-256을 식별자로 쓰고 전체 파일 SHA-256과 길이로 변경을 검사한다. 전체 사전 검증 이후 각 LF 경계의 바이트 위치로 재개한다. 이미 완료된 파일도 해시를 확인하여 변경 탐지한다.
- log_events 이벤트 ID는 PK. 동일 ID+동일 정규화 payload의 재전송은 no-op, 다른 payload는 충돌로 중단한다. log_file_checkpoints와 동일 트랜잭션에서 커밋한다. 커밋 결과가 유실되어도 재시작 시 DB 체크포인트가 권위 있는 상태다. 경쟁 수집기는 행 잠금으로 체크포인트를 비교한다.
- 이벤트 저장은 batch 단위 원자성이다. 한 파일의 앞 배치가 이미 저장된 이후 후속 충돌이 발생할 수 있다. 문제 파일의 기록/체크포인트와 원본은 보존된다. 자동 수정/삭제/이동 및 파일 보관 만료는 구현하지 않았다.
- 재분석 대상 파일의 마지막 행 LF 누락은 오류다. 작성 완료 파일은 수정 불가로 운영해야 한다. reparse/symlink를 검사하지만 경로 교체 경쟁이나 비협조적 POSIX 쓰기/원격 파일시스템 변경까지 방어하는 경계는 아니다. 운영 ACL·원자적 seal·신뢰된 spool이 필수다.
- DB 연결 문자열·원문 payload·예외 메시지는 운영 콘솔에 출력하지 않는다. 계정 식별자와 JSON payload는 개인정보로 취급해야 하며 DB 접근 및 보존 정책을 별도 적용한다.
- 해시 검증은 매 스캔 완료 파일에도 수행한다. 장기 누적 시 디스크 I/O 및 DB 조회 비용이 커질 수 있다. 행별 INSERT/중복 확인 방식은 정확성 우선이며 고처리량 측정 및 보관 정책은 후속 작업이다.

## 검증

`dotnet GameServer/Bin/Release/Game.LogServer.dll --self-test`는 임시 디렉터리와 메모리 저장소만 사용한다. 실제 EventFileWriter와 FileCollector를 통해 활성 파일 제외, 중간 실패/복구, 완료 재수집, 중복·충돌, 손상 파일, scope 격리, 취소를 검사한다. DB 연결/트랜잭션 검증을 대체하지 않는다.

별도 테스트 DB에 위 schema/identity를 초기화하여 Global/Group 각각 생성·접속 실패·동일 파일 재실행·동일 이벤트 중복·잘못된 scope·DB 강제 중단 및 재시작을 시험해야 한다. 실제 운영 DB에서 파괴적인 테스트를 수행하지 않는다.

이번 작업에서는 Python LG14 회귀 5개를 실행해 모두 통과했다. C# 전체 빌드, 자체 테스트, MySQL DDL/트랜잭션 실행은 SDK/MySQL 및 루트 SharedPackages.props 부재로 미실행이다. EL08의 DatabaseMigrator/토폴로지/배포/GameTool 연동은 포함하지 않는다.
