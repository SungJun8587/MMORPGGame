# CFG24 HF1 — DatabaseProvisioner 상세 진단

CFG24까지 적용 후 저장소 루트에 덮어쓰기. GameTool/Scripts 및 실제 JSON, SQL, MySQL 데이터는 수정하지 않는다.

기존 출력에 DB 목록이 없고 InvalidDataException만 표시되는 경우, 구성/SQL 계획 생성에서 중단됐을 가능성이 높다. 이 패치는 해당 검증의 실패 코드와 필드/SQL 파일 경로를 출력한다. 비밀번호, 연결 문자열, SQL 본문 및 원본 MySQL 예외 메시지는 출력하지 않는다.

## 재현

저장소 루트에서:
```powershell
.\Initialize-Database.bat
.\Validate-Database.bat
```
첫 명령은 -Apply 없이 실행하면 오프라인 Plan 모드다. DB에 접속하거나 생성하지 않는다. 두 번째는 MySQL 읽기 검증까지 수행한다. 검사 실패를 우회하거나 DB를 초기화하지 말 것.

| 코드 | 의미 및 확인 |
|---|---|
| CFG-FIELD / CFG-JSON / CFG-VERSION | 표시된 JSON 필드/구문/버전 확인 |
| CFG-MYSQL-ROOT / CFG-MYSQL-DUP-USER | 그룹별 앱 DB 사용자 분리 (root 사용 금지) |
| CFG-MYSQL-DUP-DB / CFG-DB-REF | 통합 계정 DB와 각 그룹 DB를 별도 참조/대상으로 지정 |
| CFG-REDIS-DUP | 같은 Redis endpoint에서 DB index 중복. 예: 0,1,2 |
| CFG-SQL-FILE | CFG12~23 누적 적용 여부 및 표시된 SQL 누락 확인 |
| CFG-SQL-HASH | 릴리스 SQL 체크섬 불일치. 기존 적용 SQL을 임의 수정하거나 manifest/DB 이력 체크섬을 덮어쓰지 말 것 |
| DB-HISTORY-MISSING / DB-HISTORY-NOT-READY | 기존 DB 관리 이력 또는 ready/pending 문제. 기존 데이터 보존, 오프라인 조사 |
| DB-LOGIN / DB-PERMISSION / DB-MISSING | MySQL 접속/권한/DB 존재 확인 |

테스트: `py -3 .\GameTest\DatabaseProvisioner\test_diagnostics.py` (.NET 8 SDK 필요). 임시 디렉터리에서 Plan 모드만 실행하며 MySQL에는 접속하지 않는다. 작성 환경에 .NET SDK/MySQL이 없어 해당 CLI 회귀 실행은 미수행. 실제 원인을 특정하려면 재실행 결과가 필요하다.
