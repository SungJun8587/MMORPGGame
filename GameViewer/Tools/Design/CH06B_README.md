# CH06B 설계 데이터
실행용 데이터가 아닌 설계 초안. Zone1은 CH06A 보고서의 레이어를 보존한다.
Zone2~4는 제안이며 실제 ZoneRule, Spawn, Block, ZoneLink에 등록하지 않는다.
bounds = [x,y,width,height], 좌표는 월드 단위, 설계상 북쪽은 y 감소.
도로는 중심선 후보이며 충돌 및 수면 통과 검증 전이다. 포털은 위치 후보일 뿐 연결 대상은 미정.
기본 PPU 8, 주요 경관 16, 청크 1024px. LOD는 후속 컴파일러에서 생성한다.
