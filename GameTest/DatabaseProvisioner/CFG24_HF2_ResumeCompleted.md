# CFG24 HF2 — MySQL 1045 host 진단 및 완료 DB 보존

CFG24 HF1 이후 적용. 기존 SQL/manifest/설정/데이터는 변경하지 않는다.
초기화 과정에서 account 스키마 완료 후 앱 계정 로그인 1045가 발생하면
account DB 및 사용자 일부가 이미 존재할 수 있다. 일반 Initialize는 재실행하지 말고
아래 절차로 먼저 상태/인증을 확인한다.

1. 모든 writer 정상 정지, DB 백업. 기존 SQL/이력/guard를 삭제하거나 초기화하지 않는다.
2. HF2 적용 후 같은 환경변수 설정 PowerShell에서 Validate-Database.bat 실행.
   MySQL 1045 메시지 형식에 맞으면 [DB-LOGIN-HOST] 줄에 서버가 관측한 접속 Host만 출력한다.
3. MySQL 관리자 세션에서 사용자 Host 및 상태를 읽기 확인한다.
   SELECT User,Host,plugin,account_locked FROM mysql.user WHERE User IN ('account','game01','game02');
   SELECT id,db_role,ready,pending_version,target_version FROM account.cfg_db_provision_state;
   SELECT version,name FROM account.schema_version ORDER BY version;
   SELECT TABLE_SCHEMA,COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA IN ('account','game01','game02') GROUP BY TABLE_SCHEMA;
   account 관리 이력은 ready=1/pending_version=NULL/target_version=1, role=account, version=1이어야 한다.
   실제 검증은 HF2가 체크섬/핵심 테이블까지 수행한다.
4. MySQL에서 실제 observed Host와 기존 계정 Host가 일치하지 않는 경우에만
   기존 계정이 이번 초기화에서 만든 전용 앱 계정이고 새 Host의 동일 User가 없으며 다른 사용처가 없는 것을 확인하여
   관리자가 RENAME USER 'account'@'localhost' TO 'account'@'<실제 observed Host>'; 실행 가능.
   '<실제 observed Host>'는 예시가 아닌 실제 값을 사용한다. 원본 Host도 조회 결과와 일치해야 한다.
   비밀번호는 보존되므로 원래 입력값을 동일 환경변수로 사용한다. Host가 일치하는 경우에는 암호/잠금 등 인증 상태를 조사한다.
   권한 확인은 SHOW GRANTS FOR 해당 계정으로 실행한다. 일반적으로 해당 DB SELECT,INSERT,UPDATE,DELETE만 필요.
   모든 Host를 허용하는 '%' 및 DROP DATABASE/USER는 권하지 않는다.
5. game01/game02가 비어 있고 두 앱 사용자도 아직 없을 때:
   .\Initialize-Database.bat -Apply -Offline -ResumeCompleted -UserHost '<실제 observed Host>'
   완료 DB는 앱 로그인, exact migration history, 핵심 테이블, 기존 guard/recovery 조건 검증 통과 시에만 변경 없이 SKIP.
   아직 빈 DB만 초기화한다. pending 미완료 migration, legacy DB, 사용자 충돌은 그대로 차단한다.
   나머지 빈 DB의 사용자가 모두 미리 존재하면 원래와 같이 -ExistingUsers를 명시하고 필요한 권한을 확인한다.
   나머지 대상 중 일부 사용자만 존재하면 안전상 자동 혼합 진행하지 않는다. 상태를 검토한다.
6. .\Validate-Database.bat
   검증 성공 후 관리자 환경변수는 현재 세션에서 제거한다.

신규 앱 사용자 생성 전에 관리자 접속의 SELECT USER()로 관측 Host를 점검한다.
신규 DB/schema 적용 전 앱 로그인까지 확인한다. 직접 외부 SQL 수정과 원격 writer를 차단해야 한다.
-ResumeCompleted에는 -Apply -Offline 필수. 이 옵션은 실패한 DDL을 재시도하거나 marker를 강제로 수정하지 않는다.
Docker 네트워크 변경으로 정확한 Host가 달라질 수 있으므로 이후 운영 환경은 별도 설계 필요.

작성 환경에 .NET SDK/PowerShell/MySQL이 없어 실컴파일 및 접속 테스트 미수행.
ZIP 경로, BOM 및 소스상 옵션 전달/가드 순서 확인.
