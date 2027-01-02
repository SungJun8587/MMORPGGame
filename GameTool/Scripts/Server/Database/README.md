# 통합 데이터베이스 관리 (DBM06)

실행 기준: 프로젝트 루트의 GameServer/Config, DatabaseMigrator/Schema. 로그 DB는 비활성 그룹도 포함해 생성합니다.
모든 쓰기 명령은 -Apply -Offline를 함께 지정하기 전에는 계획만 출력합니다.
DBA, 앱 계정과 로그 읽기/쓰기 계정 암호는 Set-DatabasePasswords.bat의 열린 PowerShell 세션에서 입력합니다.
로컬 Docker MySQL 8, TLS, 정확한 서버 관측 client host, lower_case_table_names=0 필요.

| 배치 | 기능 |
|---|---|
| Build-DatabaseMigrator.bat | Release 빌드 |
| Plan-AllDatabases.bat | 오프라인 이름/설정/SQL 체크섬 확인 |
| Set-DatabasePasswords.bat | 현재 PowerShell 세션에만 암호 저장 |
| Create-AllDatabases.bat | 전체 미생성 DB와 스키마 구축, 정상 기존 DB 유지 |
| Update-AllDatabases.bat | 스키마/로그 파티션 및 경제 확장 적용, 백업 선행 |
| Validate-AllDatabases.bat | 전체 연결/스키마 검사 |
| Get-AllDatabaseStatus.bat | 전체 상태 (누락/접속 오류도 실패로 표시) |
| Get-AllDatabaseHistory.bat | 데이터 migration history + 로그 작업 이력 |
| Backup-AllDatabases.bat | 기존 DB 백업 및 SHA256 확인 |
| Drop-AllDatabases.bat | 설정 DB만 삭제, 대화형 확인 및 백업 필수 |
| Reset-AllDatabases.bat | 전체 관리 DB 삭제 후 재구축, 사용자 계정은 보존 |
| Migrate-LegacyDatabases.bat | 기존 DB의 데이터를 새 이름으로 복사; 기존 DB는 보존 |

전용 단일 LogDB 파티션/숫자 ID/이력/백업·복구용 Invoke-LogDbMigration, Invoke-LogDbOperations, Invoke-LogDbRecovery 및 데이터 무결성 Verify-AccountGameDb는 유지됩니다.
모든 일반 배치의 공용 구현은 Invoke-DatabaseManager.ps1 및 DatabaseMigrator --all-db 입니다.

상세 안전 제약, 예제, 실행 순서는 배포 패치의 Database-Architecture.md 참조.
