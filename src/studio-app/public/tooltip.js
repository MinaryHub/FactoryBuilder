(() => {
  const STORAGE_KEY = 'fb_help_mode_v2';
  const LEGACY_KEY = 'fb_easy_help_enabled';
  const savedMode = localStorage.getItem(STORAGE_KEY);
  let helpMode = savedMode
    ? savedMode
    : (localStorage.getItem(LEGACY_KEY) === 'off' ? 'off' : 'smart'); // 'smart' | 'off' | 'full'
  let tooltipEl = null;
  let activeKey = '';
  let showTimer = null;
  let lastX = 0;
  let lastY = 0;
  let shownAtX = 0;
  let shownAtY = 0;

  // Ordered from most specific (buttons/inputs/cells) to broader containers/cards
  const HELP_RULES = [
    // --- Help Toggle Button itself ---
    {
      selector: '#helpToggleBtn, #hmiHelpToggleBtn',
      key: 'help-toggle',
      badge: '표시 모드 전환',
      title: '❓ 마우스 도움말 모드 전환 (요약 → OFF → 상세)',
      desc: '[요약] 꼭 필요한 버튼 위에서 1초간 멈췄을 때만 작게 표시 | [OFF] 도움말 완전 끔 | [상세] 캔버스·표 포함 전체 초보자 가이드 표시.',
      tip: '작업에 집중하실 때는 [요약] 또는 [OFF] 모드를 권장합니다.'
    },

    // --- PackML Master Equipment Controls (Studio & Touch HMI) ---
    {
      selector: '[data-packml="Reset"]',
      key: 'packml-reset',
      badge: '운전 준비 (1단계)',
      title: '🔄 원점 초기화 (RESET)',
      desc: '설비의 모든 모터와 실린더를 안전한 초기 위치(홈 위치)로 되돌리고, 자동운전을 시작할 수 있는 대기 상태(IDLE)로 만듭니다.',
      tip: '처음 생산을 시작하거나 정지(STOP)한 뒤에는 가장 먼저 [RESET] 버튼을 눌러 주세요.'
    },
    {
      selector: '[data-packml="Start"]',
      key: 'packml-start',
      badge: '자동 생산 (2단계)',
      title: '▶️ 자동운전 시작 (START)',
      desc: '설비가 스스로 부품을 집고, 카메라로 위치를 맞추고, 조립하는 연속 자동 생산(EXECUTE)을 시작합니다.',
      tip: '설비 상태가 [IDLE]일 때 작동합니다. 만약 눌리지 않는다면 먼저 [RESET]을 눌러 준비 상태로 만들어 주세요.'
    },
    {
      selector: '[data-packml="Hold"]',
      key: 'packml-hold',
      badge: '일시정지',
      title: '⏸️ 안전 일시정지 (HOLD)',
      desc: '진행 중인 작업을 잃어버리지 않고 현재 단계에서 설비를 안전하게 잠시 멈춥니다(HELD).',
      tip: '자재를 점검한 뒤 [UNHOLD(복구 재개)]를 누르면 멈췄던 지점부터 이어서 생산합니다.'
    },
    {
      selector: '[data-packml="Unhold"]',
      key: 'packml-unhold',
      badge: '운전 재개',
      title: '⏯️ 복구 및 운전 재개 (UNHOLD)',
      desc: '일시정지(HELD)되었거나 가벼운 센서 알람으로 멈춘 설비의 알람을 지우고 멈췄던 단계부터 다시 가동합니다.',
      tip: '결함 주입 스위치를 껐다면 이 버튼을 눌러 즉시 생산을 이어갈 수 있습니다.'
    },
    {
      selector: '[data-packml="Stop"]',
      key: 'packml-stop',
      badge: '운전 종료',
      title: '⏹️ 정지 (STOP)',
      desc: '현재 진행 중인 자동운전을 완전히 종료하고 정지(STOPPED) 상태로 전환합니다.',
      tip: '잠시 쉬었다 이어서 하려면 [STOP] 대신 [HOLD(일시정지)]를 사용하세요.'
    },
    {
      selector: '[data-packml="Abort"]',
      key: 'packml-abort',
      badge: '비상 차단',
      title: '🚨 비상정지 (EMO / EMERGENCY ABORT)',
      desc: '위급 상황 시 가장 하위 하드웨어 커널(L1)에서 모든 모터와 밸브 전원을 0.001초 내에 즉시 차단합니다.',
      tip: '해제하려면 위험 원인을 없앤 뒤 [CLEAR(알람 해제)] → [RESET(원점 초기화)] 순서로 누르세요.'
    },
    {
      selector: '[data-packml="Clear"]',
      key: 'packml-clear',
      badge: '비상 해제',
      title: '🧹 비상잠금 / 알람 해제 (CLEAR)',
      desc: '비상정지(ABORTED) 또는 중대 알람 원인을 조치한 후, 걸려 있는 전원 차단 잠금을 해제합니다.',
      tip: '[CLEAR] 후 이어서 [RESET]을 누르면 다시 운전 가능한 대기 상태(IDLE)가 됩니다.'
    },

    {
      selector: '#resetPaneLayoutBtn',
      key: 'reset-pane-layout',
      badge: '창 크기 복원',
      title: '📐 내부 창 가로·세로 비율 전체 초기화',
      desc: '마우스로 드래그하여 조절했던 좌·우 분할선, 노드 편집창 폭, 차트/테이블 높이를 모두 기본 화면 비율로 되돌립니다.',
      tip: '개별 분할선(Splitter)을 마우스로 더블클릭하면 해당 영역만 부분 초기화할 수도 있습니다.'
    },
    {
      selector: '#templateSelect',
      key: 'tpl-select',
      badge: '설비 종류 변경',
      title: '🏭 설비 도메인 템플릿 전환',
      desc: '하나의 플랫폼에서 [반도체 다이 본더] 설비와 [이차전지 셀 스태커] 설비 모델을 즉시 바꿔 불러옵니다.',
      tip: '템플릿을 바꾸면 순서도, 웨이퍼/배터리 트레이 지도가 해당 산업에 맞게 자동 전환됩니다.'
    },
    {
      selector: '#recipeSelect, #hmiRecipeSelect',
      key: 'rcp-select',
      badge: '제품 조건표',
      title: '📋 생산 레시피(Recipe) 선택',
      desc: '생산할 제품 종류에 따라 목표 수량, 흡착 대기시간, 카메라 허용 오차 등을 묶어 놓은 작업 조건표입니다.',
      tip: '고속 생산용 레시피와 초정밀 레시피를 바꿔 가며 택트타임과 수율 변화를 비교해 보세요.'
    },
    {
      selector: '#globalSaveBtn',
      key: 'save-reload',
      badge: '설계 반영 (Ctrl+S)',
      title: '💾 현재 프로젝트 저장 & 런타임 핫리로드',
      desc: '수정한 순서도·유닛 간 핸드셰이크·모터 티칭·래더 안전 규칙에 오류가 없는지 정적 검증한 뒤, 현재 활성 파일(projects/ 또는 templates/)에 저장하고 설비를 끄지 않고 즉시 적용합니다.',
      tip: '단축키 Ctrl + S 를 눌러도 언제든 즉시 저장됩니다.'
    },
    {
      selector: '#globalUndoBtn, #canvasUndoBtn',
      key: 'proj-undo',
      badge: '실행 취소 (Ctrl+Z)',
      title: '↩️ 편집 실행 취소 (Undo)',
      desc: '노드 이동·추가·삭제, 전이선 및 핸드셰이크 연결, 티칭값·인터락·드라이버 수정 등 직전 프로젝트 편집 상태를 단계별로 되돌립니다 (최대 80단계).',
      tip: '단축키 Ctrl + Z 로 언제든 이전 상태로 되돌릴 수 있습니다.'
    },
    {
      selector: '#globalRedoBtn, #canvasRedoBtn',
      key: 'proj-redo',
      badge: '다시 실행 (Ctrl+Y)',
      title: '↪️ 편집 다시 실행 (Redo)',
      desc: '실행 취소(Undo)로 되돌렸던 편집 단계를 다시 앞으로 복원합니다.',
      tip: '단축키 Ctrl + Y 또는 Ctrl + Shift + Z 를 사용할 수 있습니다.'
    },
    {
      selector: '#btnProjectNew',
      key: 'proj-new',
      badge: '프로젝트 생성 (Alt+N)',
      title: '📄 새 설비 프로젝트 생성',
      desc: '빈 표준 설비 프로젝트(안전 인터락·기본 2축·실린더·기본 시퀀스 자동 구성)로 새로 시작하거나, 기존 장비 템플릿을 복제하여 독립된 새 프로젝트(projects/<폴더명>/project.json)를 만듭니다.',
      tip: '원본 템플릿을 훼손하지 않고 나만의 신규 장비 제어 로직을 설계할 때 가장 먼저 클릭하세요! (단축키 Alt + N)'
    },
    {
      selector: '#btnProjectOpen',
      key: 'proj-open',
      badge: '프로젝트 열기 (Ctrl+O)',
      title: '📂 프로젝트 열기 · 로컬 파일 가져오기',
      desc: '서버 워크스페이스(projects/)에 저장해 둔 내 프로젝트나 표준 템플릿을 목록에서 골라 열거나, 내 PC에 백업해 둔 .fbproj.json 파일을 드래그 앤 드롭으로 불러옵니다.',
      tip: '단축키 Ctrl + O 로 언제든 프로젝트 매니저 창을 열 수 있습니다.'
    },
    {
      selector: '#btnProjectSaveAs',
      key: 'proj-saveas',
      badge: '복제 저장 (Ctrl+Shift+S)',
      title: '📑 다른 이름으로 저장 · PC 파일 내보내기',
      desc: '현재 화면에서 편집 중인 설비 모델 전체를 새로운 설비 ID와 폴더명으로 복제 저장하거나, 내 PC 다운로드 폴더에 .fbproj.json 파일로 내보냅니다.',
      tip: '1호기 설정을 바탕으로 2호기·3호기 파생 프로젝트를 만들거나 USB로 백업할 때 매우 편리합니다.'
    },
    {
      selector: '#activeProjectPathChip',
      key: 'active-proj-chip',
      badge: '현재 열린 파일 경로',
      title: '📍 현재 편집 중인 프로젝트 저장소 위치',
      desc: '보라색(projects/...)은 사용자가 직접 생성·저장한 독립 프로젝트이고, 하늘색(templates/...)은 기본 제공 레퍼런스 템플릿입니다.',
      tip: 'Ctrl + S 를 누르면 여기에 적힌 경로의 project.json 파일이 즉시 업데이트됩니다.'
    },
    {
      selector: '#pmLocalDropzone',
      key: 'pm-dropzone',
      badge: 'PC 파일 불러오기',
      title: '💻 로컬 PC 프로젝트 파일(.fbproj.json) 가져오기',
      desc: '다른 PC에서 작업했거나 백업해 둔 프로젝트 JSON 파일을 이 점선 영역에 마우스로 끌어다 놓으면 자동으로 문법·인터락 검증 후 설비에 로드됩니다.',
      tip: '우측 [내 PC 파일 선택...] 버튼을 클릭해 탐색기에서 파일을 골라도 됩니다.'
    },
    {
      selector: '#btnDownloadCurrentProject, [data-pm-export]',
      key: 'pm-export-btn',
      badge: '외부 백업용 파일',
      title: '⬇️ 설비 프로젝트 JSON 파일 PC 다운로드',
      desc: '설비의 모든 축 좌표, I/O 배선, 유닛 순서도, C# 스크립트, 레시피를 단일 .fbproj.json 파일로 내 PC에 저장합니다.',
      tip: 'Git 버전 관리에 넣거나 현장 다른 장비 제어 PC로 그대로 옮겨 열 수 있습니다.'
    },
    {
      selector: '#projectManagerModal .pm-modal-card',
      key: 'pm-modal',
      badge: '프로젝트 통합 관리',
      title: '🗂️ 설비 프로젝트 파일 매니저',
      desc: '신규 설비 프로젝트 생성, 서버 저장 프로젝트 열기/삭제, 다른 이름으로 파생 저장, 로컬 PC JSON 파일 내보내기/가져오기를 한곳에서 수행합니다.',
      tip: '상단 탭을 눌러 [열기], [새 프로젝트 생성], [다른 이름으로 저장] 화면을 전환하세요.'
    },
    {
      selector: '#studioRoleSelect, #hmiRoleBtn, #hmiRoleBadge',
      key: 'rbac-role',
      badge: '작업자 오조작 방지',
      title: '🔐 보안 권한 등급 (Operator / Engineer / Admin)',
      desc: '현장 운전자(Operator) 모드에서는 실수로 설정이 바뀌거나 모터가 수동 조작되지 않도록 안전하게 잠깁니다.',
      tip: 'PIN은 설비 관리자에게 문의하십시오. 서버 환경변수 FB_PIN_ENGINEER / FB_PIN_ADMIN 으로 변경할 수 있습니다.'
    },
    {
      selector: 'a[href="/hmi.html"]',
      key: 'open-hmi',
      badge: '현장 화면 열기',
      title: '🖥️ 현장 오퍼레이터 전용 터치 HMI 열기',
      desc: '복잡한 설계 메뉴를 숨기고, 공장 현장 작업자가 장갑을 끼고 큰 버튼으로 쉽게 운전할 수 있는 터치스크린 화면을 새 창으로 엽니다.',
      tip: 'Studio 화면과 실시간으로 연결되어 있어 한쪽에서 조작하면 다른 쪽도 동시에 움직입니다.'
    },
    {
      selector: 'a[href="/"]',
      key: 'open-studio',
      badge: '설계 화면 이동',
      title: '⚙️ 엔지니어링 Studio IDE로 돌아가기',
      desc: '순서도 편집, 래더 회로도, 비전 보정, SPC/FDC 통계 분석 등 10개 전문 엔지니어링 탭이 있는 통합 개발 화면으로 이동합니다.',
      tip: '설비 파라미터 수정이나 상세 원인 분석이 필요할 때 클릭하세요.'
    },
    {
      selector: '#halBackendBadge',
      key: 'hal-badge',
      badge: '실시간 제어 엔진',
      title: '⚡ HAL 하드웨어 제어 커널 상태',
      desc: '모터와 센서를 초고속으로 제어하는 Rust 네이티브 실시간 엔진(factory_hal.dll)이 정상 연결되어 작동 중임을 나타냅니다.',
      tip: '비상정지 시 소프트웨어 지체 없이 하드웨어 출력을 즉시 0으로 끊어주는 핵심 안전 장치입니다.'
    },
    {
      selector: '#lotCountVal, #hmiLotText, #hmiLotBar',
      key: 'lot-count',
      badge: '생산 진척도',
      title: '📦 LOT 현재 생산 수량 / 목표 수량',
      desc: '현재 레시피에 설정된 목표 개수 중 몇 개를 완성했는지 실시간으로 보여줍니다.',
      tip: '목표 수량을 모두 채우면 설비가 자동으로 생산 완료(COMPLETE) 상태로 멈추고 DB에 기록을 남깁니다.'
    },
    {
      selector: '#estopBadge',
      key: 'estop-badge',
      badge: '비상전원 감시',
      title: '🛡️ E-STOP(비상정지) 래치 상태',
      desc: '[정상](초록)이면 비상정지 회로가 정상이며, [걸림](빨강)이면 안전문 개방이나 비상 버튼으로 모든 출력이 잠긴 상태입니다.',
      tip: '빨간색일 때는 어떠한 모터 이동이나 출력 강제 켜기도 안전 규정에 의해 차단됩니다.'
    },
    {
      selector: '#packMlBadge, #hmiPackMlText',
      key: 'packml-state',
      badge: '국제 표준 상태',
      title: '🚦 설비 마스터 상태 (ISA-88 / PackML)',
      desc: '현재 설비 상태입니다: 정지됨 → [원점 초기화] → 운전 준비 완료 → [자동 시작] → 자동 운전 중. 일시정지됨·생산 완료·비상정지됨도 있습니다. (국제 표준 PackML 상태를 한국어로 표시)',
      tip: '바로 아래 [다음 할 일] 줄이 지금 눌러야 할 버튼을 알려 줍니다.'
    },
    {
      selector: '.tower-lamp',
      key: 'tower-lamp',
      badge: '3색 경광등',
      title: '🚨 설비 3색 타워 램프',
      desc: '멀리서도 설비 상태를 한눈에 알 수 있는 신호등입니다. 초록=정상 자동생산 중, 노랑=대기/일시정지, 빨강=알람/비상정지.',
      tip: '실제 공장 장비 상단에 달린 경광등 출력(DO_TowerLampGreen 등)과 실시간으로 연동됩니다.'
    },
    {
      selector: '#hmiGemChip',
      key: 'hmi-gem-chip',
      badge: '중앙서버 연결',
      title: '🌐 공장 중앙 서버(MES) 원격 제어 모드',
      desc: 'GEM REMOTE이면 공장 중앙 서버가 이 설비를 원격 시작/레시피 변경할 수 있고, GEM LOCAL이면 현장 작업자만 조작할 수 있습니다.',
      tip: 'Studio의 [4. 양방향 GEM] 탭에서 모드를 자유롭게 바꿀 수 있습니다.'
    },
    {
      selector: '#hmiOeeChip',
      key: 'hmi-oee-chip',
      badge: '설비 종합 효율',
      title: '📊 실시간 종합설비효율 (OEE %)',
      desc: '설비가 쉬지 않고 제 속도로 양품만 얼마나 알차게 생산하고 있는지 0~100% 점수로 보여줍니다.',
      tip: '괄호 안 약어는 현재 상태(PRD=생산중, SBY=대기중, UDT=고장정지)를 뜻합니다.'
    },
    {
      selector: '#hmiHealthChip, #fdcHealthBadge',
      key: 'health-chip',
      badge: '예지보전 건강점수',
      title: '💚 설비 기계 건강도 (FDC Health %)',
      desc: '모터 힘(토크), 진동, 진공 압력의 미세한 이상 변화를 분석해 기계가 고장 나기 전 건강 상태를 100점 만점으로 알려줍니다.',
      tip: '점수가 80% 아래로 떨어지면 볼스크류 윤활이나 베어링 마모 점검이 필요하다는 신호입니다.'
    },

    // --- 10 Navigation Tabs ---
    {
      selector: '[data-tab="tab-twin"]',
      key: 'nav-1',
      badge: '설계 · 순서도 & 운전 관제',
      title: '다중 유닛 순서도(FSM) 저작 · 핸드셰이크 & 실시간 기구 관제',
      desc: '설비가 어떤 순서로 움직일지 블록 화살표로 설계하고, 우측에서 유닛 간 동기화 핸드셰이크 신호, 서보축·액추에이터 실시간 상태 및 결함 주입 시험을 수행합니다.',
      tip: '[원점 초기화] → [자동 시작]을 누르면 가상 설비로 시퀀스가 돌아가며, 지금 실행 중인 스텝이 그림에서 강조됩니다.'
    },
    {
      selector: '[data-tab="tab-hal"]',
      key: 'nav-2',
      badge: '연결 · 시운전 & 안전회로',
      title: '하드웨어 티칭 · I/O 강제(Force) · 래더 회로도',
      desc: '모터 목표 위치 설정, 센서 강제 켜기/끄기 배선 테스트, 실린더 반응 속도 측정, 실시간 전기 안전 회로도(래더)를 한곳에서 다룹니다.',
      tip: '장비 첫 시운전이나 왜 모터가 안 움직이는지 안전 차단 원인을 찾을 때 가장 유용합니다.'
    },
    {
      selector: '[data-tab="tab-equipment"]',
      key: 'nav-equipment',
      badge: '연결 · 설비 구성',
      title: '축 · 기구 · I/O · 신호 · 알람 · 레시피 · 유닛 편집',
      desc: '설비를 이루는 것을 표에서 추가·복사·삭제하고 이름을 바꿉니다. 이름을 바꾸면 스텝·조건·인터락에서 쓰이는 곳도 함께 바뀌고, 지우기 전에는 쓰이는 곳을 보여 줍니다.',
      tip: '위쪽 상자가 저장하기 전에 고칠 것을 알려 줍니다. 줄을 누르면 고칠 곳으로 갑니다.'
    },
    {
      selector: '[data-tab="tab-history"]',
      key: 'nav-history',
      badge: '생산·분석 · 이력',
      title: '알람 이력 · 자주 나는 알람 · 생산 실적',
      desc: '언제 어떤 알람이 얼마나 켜져 있었는지, 시간대별로 양품과 불량을 몇 개 만들었는지 봅니다. 프로그램을 껐다 켜도 남습니다.',
      tip: '[CSV로 받기]로 엑셀에서 열 수 있습니다.'
    },
    {
      selector: '[data-tab="tab-codegen"]',
      key: 'nav-3',
      badge: '설계 · 코드 & 버전비교',
      title: 'C# 코드 자동 생성 & 설정 변경 비교(Diff)',
      desc: '화면에서 설정한 장비를 실제 C# 프로그램 코드로 자동 변환해 보여주고, 과거 저장본(스냅샷)과 현재 설정의 차이점을 비교해 줍니다.',
      tip: '설정을 잘못 건드렸을 때 이전 스냅샷으로 단 한 번에 되돌릴(복원) 수 있습니다.'
    },
    {
      selector: '[data-tab="tab-drivers"]',
      key: 'nav-4',
      badge: '연결 · 통신 & 중앙관제',
      title: '하드웨어 SDK · EtherCAT · 양방향 SECS/GEM',
      desc: '실제 모션 제어기·PLC 연결 상태와 초고속 모터 통신망(EtherCAT), 공장 중앙 서버(MES) 원격 제어 명령을 테스트하는 화면입니다.',
      tip: '[양방향 SECS/GEM 관제] 버튼을 누르면 중앙 서버에서 원격으로 설비를 켜고 레시피를 내려보내는 테스트를 할 수 있습니다.'
    },
    {
      selector: '[data-tab="tab-logs"]',
      key: 'nav-5',
      badge: '고급 · 블랙박스 기록',
      title: '영구 감사(Audit) 이력 & 실시간 로그',
      desc: '누가 언제 레시피를 바꾸고 어떤 알람이 발생했는지 모든 기록을 파일로 영구 보관하고 엑셀(CSV)로 내려받는 화면입니다.',
      tip: '품질 감사나 야간 무인 가동 중 발생한 알람 원인을 추적할 때 사용합니다.'
    },
    {
      selector: '[data-tab="tab-fat"]',
      key: 'nav-6',
      badge: '검증 · 출하 자동시험',
      title: '자동 출하 품질 검증기 (FAT Runner)',
      desc: '비상정지, 충돌 방지, 안전문 개방, 센서 고장 복구, 연속 생산 등 6가지 필수 안전 시험을 버튼 하나로 자동 수행합니다.',
      tip: '검증 후 [Markdown 성적서 다운로드]를 누르면 고객사 제출용 공인 시험 성적서가 발급됩니다.'
    },
    {
      selector: '[data-tab="tab-scope"]',
      key: 'nav-7',
      badge: '검증 · 파형 & 속도분석',
      title: '100Hz 고속 오실로스코프 & 병목 분석기',
      desc: '0.01초 간격으로 모터 위치·속도·진공압 변화를 파형 그래프로 그리고, 전체 공정 중 가장 시간을 많이 잡아먹는 느린 구간을 찾아줍니다.',
      tip: '생산 속도(UPH)를 더 빠르게 튜닝하고 싶을 때 오른쪽 [병목 #1] 단계를 확인하세요.'
    },
    {
      selector: '[data-tab="tab-vision"]',
      key: 'nav-8',
      badge: '연결 · 카메라 정렬',
      title: '머신비전 부품 정렬 & 좌표 캘리브레이션',
      desc: '카메라로 부품의 십자(+) 마크를 찍어 틀어진 위치·각도와 스크래치 불량을 찾아내고, 카메라 픽셀을 실제 mm 길이로 맞춰주는 화면입니다.',
      tip: '불량(NG) 판정 시 찍힌 사진은 자동으로 디스크에 저장되어 아래 목록에서 언제든 다시 볼 수 있습니다.'
    },
    {
      selector: '[data-tab="tab-spc"]',
      key: 'nav-9',
      badge: '생산·분석 · BangDB & 품질통계',
      title: 'BangDB 장기 이력 · SPC 공정능력 · FDC 예지보전',
      desc: '모든 사이클 데이터를 임베디드 BangDB(B+Tree WAL)에 저장하여 품질 안정성 점수(Cpk)를 계산하고, 모터 과부하나 베어링 마모를 고장 전에 미리 잡아냅니다.',
      tip: '[🌐 BangDB 콘솔] 버튼으로 실시간 SQL 웹 콘솔에 접속하거나 BangDB Manager로 직접 연결할 수 있습니다.'
    },
    {
      selector: '[data-tab="tab-wafer-oee"]',
      key: 'nav-10',
      badge: '생산·분석 · 웨이퍼맵 & 효율',
      title: '2D 웨이퍼/트레이 빈 맵 & OEE 가동효율 · SOP',
      desc: '원형 웨이퍼(또는 배터리 트레이)의 각 칸별 양품(OK)/불량(NG) 지도를 실시간으로 보여주고, 종합설비효율(OEE)과 알람 조치 매뉴얼(SOP)을 제공합니다.',
      tip: '웨이퍼 지도의 칸을 마우스로 클릭하면 불량 의심 칸을 미리 건너뛰기(Skip) 설정할 수 있습니다.'
    },
    {
      selector: '[data-tab="tab-logistics"]',
      key: 'nav-11',
      badge: '생산·분석 · E84 물류 & 라인 관제',
      title: 'SEMI E84 OHT/AGV 자동 물류 & 멀티설비 라인 통합 관제',
      desc: '천장 OHT / 바닥 AGV 무인 반송차가 설비 로드포트(LP1)에 자재(FOUP/트레이)를 자동으로 싣고 내리는 8핀 광통신(SEMI E84)과, 앞·뒤 공정 4대 설비 라인 전체의 병목(TOC)·균형률을 한눈에 지휘합니다.',
      tip: '[📥 캐리어 자동 반입(Load)]을 누르면 무인 반송차가 새 자재를 내려놓고 자동으로 LOT 생산까지 시작합니다!'
    },
    {
      selector: '[data-tab="tab-trace-apc"]',
      key: 'nav-12',
      badge: '생산·분석 · 역추적 · R2R · 블랙박스',
      title: 'RFID/BCR 전수 자재 역추적 · Run-to-Run 자동 보정 · 3D 블랙박스 리플레이',
      desc: '개별 칩·배터리 셀의 출생기록부(BangDB e-DHR)를 1:1 추적하고, 열변위 오차를 스스로 잡아주는 폐루프 자동 보정(R2R APC)과, 알람 사고 순간을 3D 슬로모션으로 되감아 보는 블랙박스를 제공합니다.',
      tip: '무인 야간 가동 중 알람이 나도 블랙박스 슬라이더를 움직이면 사고 3초 전~직후 모터 위치와 센서를 0.02초 단위로 범인 색출하듯 확인할 수 있습니다!'
    },
    {
      selector: '[data-tab="tab-rt-scurve"]',
      key: 'nav-13',
      badge: '고급 · S-Curve 모션 & Ubuntu RT',
      title: '7구간 S-Curve 무진동 궤적 설계기 & Ubuntu Server 실시간(RT) 커널 관제',
      desc: '모터 출발·정지 시 덜컹거리는 충격을 없애주는 부드러운 7구간 S-Curve 모션 파형을 계산하고, 모니터 없는 우분투 서버(Ubuntu Server)의 실시간 스캔 오차(µs 지터)와 하드웨어 워치독을 감시합니다.',
      tip: '고속 픽앤플레이스에서 비전 카메라가 흔들림 없이 바로 찍을 수 있도록 진동을 줄일 때 꼭 확인하세요!'
    },

    // --- Tab 1 Controls (Multi-Unit Swimlanes, Drag-and-Drop Wiring & Side Inspector) ---
    {
      selector: '.unit-drag-port',
      key: 'unit-drag-port',
      badge: '드래그 앤 드롭 연결',
      title: '🔗 유닛 간 핸드셰이크 드래그 포트',
      desc: '이 고리 아이콘을 마우스로 잡고 다른 유닛 카드나 캔버스 노드 위에 놓으면, 두 유닛이 서로 신호를 주고받도록(핸드셰이크) 즉시 연결합니다!',
      tip: '로더가 본드헤드에 "자재 준비됨" 신호를 보내거나, 본드헤드가 언로더에 "작업 완료"를 알릴 때 끌어다 놓기만 하세요.'
    },
    {
      selector: '.unit-pill, .unit-card, .unit-lane-header',
      key: 'unit-card',
      badge: '세부 공정 파트',
      title: '🧩 병렬 동작 유닛(Unit) 선택 & 드롭 타겟',
      desc: '설비 안에는 부품을 공급하는 파트(로더), 조립하는 파트(본드헤드), 배출하는 파트(언로더)가 동시에 각자의 순서대로 움직입니다.',
      tip: '클릭하면 해당 유닛을 선택하며, 다른 유닛의 ⊕ 포트나 🔗 아이콘을 이 카드 위에 드롭해 유닛끼리 바로 연결할 수도 있습니다.'
    },
    {
      selector: '#toggleMultiUnitViewBtn',
      key: 'multi-unit-view-btn',
      badge: '통합 뷰 전환',
      title: '🌐 다중 유닛 통합 연결 뷰 / 단일 유닛 집중 뷰 전환',
      desc: '켜면 설비 내 모든 유닛(로더·본드헤드·언로더)의 순서도와 보라색 유닛 간 핸드셰이크 연결선을 한 화면에 나란히 펼쳐 보여줍니다.',
      tip: '유닛끼리 마우스 드래그 앤 드롭으로 연결할 때는 [🌐 전체 유닛 보기] 상태가 가장 편리합니다!'
    },
    {
      selector: '#addUnitBtn',
      key: 'add-unit',
      badge: '유닛 확장',
      title: '➕ 새 병렬 유닛 추가',
      desc: '설비에 검사 스테이지나 버퍼 컨베이어 같은 새로운 독립 동작 파트를 하나 더 추가합니다.',
      tip: '추가한 뒤 노드의 ⊕ 포트를 기존 유닛으로 드래그해 핸드셰이크 신호를 연결하고 [저장 & 핫리로드]를 누르세요.'
    },
    {
      selector: '#addStateBtn',
      key: 'add-state',
      badge: '동작 블록 추가',
      title: '➕ 순서도 동작 단계(상태 노드) 추가',
      desc: '현재 선택된 유닛의 순서도에 새로운 동작 칸(예: 모터 이동, 실린더 전진, 대기 등)을 하나 만듭니다.',
      tip: '생성된 블록을 클릭하면 바로 오른쪽 눈높이 편집창에서 동작 명령과 조건을 편리하게 수정할 수 있습니다.'
    },
    {
      selector: '#connectEdgeBtn',
      key: 'connect-edge',
      badge: '클릭 연결 모드',
      title: '🔗 2-클릭 화살표 연결 모드 (드래그 연결도 상시 지원)',
      desc: '마우스 드래그 대신 [출발 블록 클릭] → [도착 블록 클릭] 두 번 클릭으로 화살표를 잇고 싶을 때 사용하는 보조 모드입니다.',
      tip: '이 버튼을 켜지 않아도 언제든 노드 오른쪽의 보라색 [+] 포트를 마우스로 끌어 다른 노드에 놓으면 바로 연결됩니다!'
    },
    {
      selector: '#fitFsmCanvasBtn',
      key: 'fit-fsm-canvas',
      badge: '화면 정렬',
      title: '🎯 전체 순서도 화면 맞춤 (줌/이동 초기화)',
      desc: '마우스 휠로 확대·축소했거나 화면을 이동한 상태에서 모든 유닛과 노드가 한눈에 딱 들어오도록 배율을 자동 맞춤합니다.',
      tip: '빈 배경을 마우스로 잡고 끌면(Pan) 도면을 자유롭게 상하좌우로 이동할 수 있습니다.'
    },
    {
      selector: '#toggleInspectorDrawerBtn, #btnCollapseInspector',
      key: 'toggle-inspector-drawer',
      badge: '우측 편집창 개폐',
      title: '📋 우측 눈높이 노드 편집창 열기 / 접기',
      desc: '기존의 답답한 하단 창 대신 캔버스 바로 오른쪽에 세로로 길게 배치된 노드 상세 편집 서랍을 열거나 접어 캔버스를 넓게 봅니다.',
      tip: '접혀 있어도 캔버스에서 아무 노드나 클릭하면 자동으로 다시 열립니다!'
    },
    {
      selector: '#btnExpandInspector',
      key: 'expand-inspector-drawer',
      badge: '편집창 폭 조절',
      title: '⤢ 노드 편집창 넓게 보기 / 기본 폭 전환',
      desc: '복잡한 전이 조건식이나 Roslyn C# 스크립트를 길게 작성할 때 우측 편집창 가로 폭을 넓혀 쾌적하게 편집합니다.',
      tip: '작업이 끝나면 다시 눌러 캔버스 영역을 넓게 확보할 수 있습니다.'
    },
    {
      selector: '#toggleBpBtn',
      key: 'toggle-bp',
      badge: '특정 위치 멈춤',
      title: '🔴 브레이크포인트(멈춤 지점) 설정/해제',
      desc: '선택한 동작 블록 우측 상단에 빨간 점을 찍어 둡니다. 자동운전 중 이 단계에 도착하면 다음으로 넘어가지 않고 딱 멈춰서 상태를 확인시켜 줍니다.',
      tip: '멈춘 상태에서 [▶ 현재 유닛 1스텝] 버튼을 누르면 다음 단계로 한 칸 진행합니다.'
    },
    {
      selector: '#deleteStateBtn',
      key: 'del-state',
      badge: '블록 삭제',
      title: '🗑️ 선택된 순서도 블록 삭제',
      desc: '현재 선택되어 있는 동작 블록과 그 블록에 연결된 화살표를 삭제합니다.',
      tip: '가장 처음 시작하는 초기 상태(Initial) 블록은 안전을 위해 삭제되지 않습니다.'
    },
    {
      selector: '#toggleStepModeBtn',
      key: 'step-mode',
      badge: '한 단계씩 실행',
      title: '🐢 1스텝(Single-Step) 디버그 모드 전환',
      desc: '켜면 설비가 빠르게 연속으로 돌지 않고, 한 동작을 마칠 때마다 멈춰서 사람이 확인 버튼을 누를 때만 다음 단계로 넘어갑니다.',
      tip: '처음 만든 순서도가 부딪히지 않고 순서대로 잘 도는지 천천히 검증할 때 꼭 사용하세요.'
    },
    {
      selector: '#stepUnitBtn',
      key: 'step-unit',
      badge: '1칸 전진',
      title: '▶️ 현재 선택 유닛 1스텝 진행',
      desc: '1스텝 디버그 모드나 브레이크포인트에서 멈춰 있는 현재 유닛을 딱 한 단계만 다음으로 진행시킵니다.',
      tip: '특정 유닛 하나의 움직임만 세밀하게 따라가며 볼 때 편리합니다.'
    },
    {
      selector: '#stepAllBtn',
      key: 'step-all',
      badge: '전체 1칸 전진',
      title: '⏩ 모든 유닛 동시에 1스텝 진행',
      desc: '멈춰 있는 설비 내 모든 유닛들을 일제히 다음 단계로 한 칸씩 전진시킵니다.',
      tip: '유닛끼리 부품을 주고받는 타이밍을 함께 확인할 때 유용합니다.'
    },
    {
      selector: '.node-port-out-wrap',
      key: 'node-port-out',
      badge: '드래그 연결 포트',
      title: '⊕ 출력 연결 핸들 (같은 유닛 = 전이선 / 다른 유닛 = 핸드셰이크)',
      desc: '이 [+] 동그라미를 마우스로 끌어서 같은 유닛의 다른 노드에 놓으면 화살표(전이선)가 이어지고, 다른 유닛의 노드 위에 놓으면 보라색 유닛 간 동기화 신호가 연결됩니다!',
      tip: '드래그하는 동안 하늘색(내부 이동) 또는 보라색(타 유닛 연동) 안내선이 마우스를 따라갑니다.'
    },
    {
      selector: '.inter-unit-wire-group',
      key: 'inter-unit-wire',
      badge: '유닛 간 동기화 케이블',
      title: '⚡ 유닛 간 실시간 핸드셰이크 연결선',
      desc: '한 유닛이 신호(SetSignal)를 켜서 다른 유닛의 대기 조건을 깨워주는 연동 케이블입니다. 운전 중 신호가 켜지면 밝은 네온 보라색으로 흐르며 점등됩니다.',
      tip: '케이블의 신호 배지를 클릭하면 우측 편집창에서 송신·수신 연결 정보를 바로 확인하거나 해제할 수 있습니다.'
    },
    {
      selector: '.fsm-node',
      key: 'fsm-node',
      badge: '순서도 블록',
      title: '📦 공정 동작 단계 노드 (드래그 이동 & 우측 창 즉시 편집)',
      desc: '설비의 단위 동작 하나를 나타냅니다. 파란 테두리는 현재 선택된 블록, 초록 네온 테두리는 지금 실제 실행 중인 단계입니다.',
      tip: '몸통을 끌면 위치가 이동하고, 우측 [+] 포트를 끌면 다른 노드/유닛과 연결됩니다. 클릭 시 오른쪽 눈높이 편집창에 상세 설정이 표시됩니다.'
    },
    {
      selector: '#compileScriptBtn, #inspScriptCode',
      key: 'roslyn-script',
      badge: '커스텀 C# 로직',
      title: '⚡ 실시간 C# 공정 스크립트 편집 & 즉시 검증',
      desc: '복잡한 수학 계산이나 카메라 위치 보정 공식을 C# 코드로 직접 적어 넣으면, 프로그램 재설치 없이 메모리에서 즉시 컴파일해 실행합니다.',
      tip: '[⚡ 컴파일 검증] 버튼을 누르면 오타가 몇 번째 줄에 있는지 0.01초 만에 알려줍니다.'
    },
    {
      selector: '#btnInspAddInterLink, .insp-hs-pill, #interUnitLinkModal',
      key: 'insp-inter-link',
      badge: '유닛 간 협업 설정',
      title: '🔗 타 유닛 핸드셰이크 연결 관리 & 안전 체이닝',
      desc: '현재 노드가 다른 유닛과 주고받는 동기화 신호 목록입니다. 기존 모터/실린더 동작을 덮어쓰지 않고 직후에 신호 송신 스텝을 안전하게 자동 삽입할 수도 있습니다.',
      tip: '연결 항목의 유닛·노드 이름을 클릭하면 상대방 유닛의 해당 노드로 즉시 점프합니다!'
    },
    {
      selector: '#nodeInspector',
      key: 'node-inspector',
      badge: '우측 눈높이 편집창',
      title: '🛠️ 우측 도킹형 노드 & 핸드셰이크 상세 편집기',
      desc: '시선을 아래로 내릴 필요 없이 순서도 바로 옆에서 상태 이름, 디바이스 명령(자동완성 지원), 유닛 간 핸드셰이크, 다음 단계 조건을 한눈에 편집합니다.',
      tip: '수정 후 상단 [저장 & 핫리로드 (Ctrl+S)]를 누르면 정적 검증 후 실제 설비 런타임에 즉시 반영됩니다.'
    },
    {
      selector: '.hs-chip',
      key: 'hs-chip',
      badge: '유닛 간 신호등',
      title: '🤝 핸드셰이크(Handshake) 동기화 신호 칩',
      desc: '유닛끼리 부딪히지 않고 호흡을 맞추기 위해 주고받는 약속 신호입니다(예: "트레이에 부품 준비됨", "스테이지 비어 있음").',
      tip: '테스트 중 신호칩을 마우스로 클릭하면 수동으로 켜짐(ON) / 꺼짐(OFF) 상태를 강제로 바꿔볼 수 있습니다.'
    },
    {
      selector: '#liveAxisReadout, #liveDeviceReadout, #hmiAxisReadout, #hmiDeviceReadout',
      key: 'live-mech-readout',
      badge: '실시간 기구 상태',
      title: '🎛️ 서보축 엔코더 위치 & 실린더/진공 실시간 리드아웃',
      desc: '현재 프로젝트에 등록된 모든 서보축(mm/deg), 공압 실린더 스트로크(%), 진공 노즐 압력(kPa) 피드백을 장비 종류에 관계없이 실시간 수치 카드로 표시합니다.',
      tip: 'MOVING(황색)은 목표 위치 이동 중, IN-POS(초록)는 정위치 도달 완료 상태입니다.'
    },
    // --- Specific Fault Injection Checkboxes ---
    {
      selector: 'label:has([data-fault="safetyDoorOpen"])',
      key: 'fault-door',
      badge: '중대 안전 시험',
      title: '🚪 전면 안전 도어 개방 시뮬레이션 (#1002)',
      desc: '자동운전 중 작업자가 실수로 설비 문을 열었을 때, 0.01초 내에 즉시 비상정지(ABORTED)되고 모든 전원이 차단되는지 시험합니다.',
      tip: '복구 방법: 체크를 먼저 해제(문 닫음) → 상단 [CLEAR] → [RESET] 순서로 누르세요.'
    },
    {
      selector: 'label:has([data-fault="emoPressed"])',
      key: 'fault-emo',
      badge: '비상버튼 시험',
      title: '🛑 비상정지(EMO) 버섯형 버튼 작동 시뮬레이션 (#1001)',
      desc: '현장 비상정지 스위치가 눌렸을 때 하드웨어 커널이 즉시 모터·솔레노이드 출력을 0으로 끊는지 검증합니다.',
      tip: '체크가 켜져 있는 동안에는 어떤 복구 버튼이나 수동 출력도 안전상 작동하지 않습니다.'
    },
    {
      selector: 'label:has([data-fault="stageClampSensorStuck"])',
      key: 'fault-clamp',
      badge: '센서 타임아웃 시험',
      title: '🔩 스테이지 클램프 센서 끼임/단선 시뮬레이션 (#2001)',
      desc: '제품을 잡아주는 집게(클램프) 밸브는 켰지만 센서가 정해진 시간 안에 켜지지 않을 때 설비가 일시정지(HELD) 알람을 띄우는지 확인합니다.',
      tip: '체크를 끄고 [UNHOLD(복구 재개)]만 누르면 처음부터 다시 할 필요 없이 멈췄던 그 단계부터 바로 이어서 진행합니다!'
    },
    {
      selector: 'label:has([data-fault="nozzleVacuumLeak"])',
      key: 'fault-vac',
      badge: '흡착 불량 시험',
      title: '💨 피커 노즐 진공 누설 시뮬레이션 (#2003)',
      desc: '부품을 빨아들이는 진공 패드에 틈이 생겨 진공압(-65kPa)이 차지 않을 때 부품을 떨어뜨리지 않도록 즉시 멈추는지 시험합니다.',
      tip: '체크를 해제(노즐 정상화)한 뒤 [UNHOLD]를 누르면 즉시 재흡착하여 생산을 이어갑니다.'
    },
    {
      selector: 'label:has([data-fault="forceVisionAlignNg"])',
      key: 'fault-vis',
      badge: '정렬 불량 시험',
      title: '👁️ 비전 얼라인 허용 공차 초과(NG) 시뮬레이션 (#3001)',
      desc: '카메라 검사에서 부품이 너무 크게 삐뚤어졌거나 표면에 칩핑 불량이 생겼을 때 조립을 멈추고 불량 사진을 저장하는지 확인합니다.',
      tip: '발생 즉시 [8. 비전] 탭에 불량 증거 사진이 저장되고, [10. 웨이퍼 맵] 탭에 빨간 NG(BIN9) 칸이 기록됩니다!'
    },

    // --- Specific Vision Manual Trigger Buttons ---
    {
      selector: '#btnVisTrigOk',
      key: 'vis-btn-ok',
      badge: '양품 촬영',
      title: '📸 정상 정밀 촬상 (PASS)',
      desc: '정렬 마크가 정중앙 근처에 깨끗하게 놓인 정상 부품을 촬영해 0.001mm 단위 미세 보정값을 계산합니다.',
      tip: '초록색 십자선과 함께 PASS 판정이 뜨며 실시간 뷰포트 이미지가 갱신됩니다.'
    },
    {
      selector: '#btnVisTrigOffset',
      key: 'vis-btn-offset',
      badge: '보정 가능 오차',
      title: '📐 미세 위치·각도 틀어짐 촬영 (+6px, +0.6°)',
      desc: '부품이 약간 옆으로 밀리고 회전했지만 모터(X, Y, θ축)로 충분히 똑바로 돌려 맞춰 조립할 수 있는 양품 상황을 테스트합니다.',
      tip: '계산된 보정 ΔX, ΔY, Δθ 값만큼 본드헤드가 회전해 정밀하게 조립합니다.'
    },
    {
      selector: '#btnVisTrigOutTol',
      key: 'vis-btn-outtol',
      badge: '위치 이탈 불량',
      title: '⚠️ 허용 공차 초과 불량 촬영 (+25px NG)',
      desc: '부품이 레시피 허용 기준(예: 0.15mm)보다 훨씬 크게 틀어져 무리하게 조립하면 파손될 위험이 있는 불량(NG)을 재현합니다.',
      tip: '자동으로 아래 아카이브 표에 불량 시각과 어노테이션 BMP 사진이 보관됩니다.'
    },
    {
      selector: '#btnVisTrigDefect',
      key: 'vis-btn-defect',
      badge: '외관 스크래치 불량',
      title: '🔬 표면 칩핑 / 이물 오염 불량 촬영 (NG)',
      desc: '위치는 맞지만 칩 표면에 깨짐(칩핑)이나 먼지 이물이 묻어 있는 외관 불량을 카메라가 잡아내는지 테스트합니다.',
      tip: '[표면 이물 px] 수치가 기준치를 넘으면서 즉시 NG 판정을 내립니다.'
    },
    {
      selector: '#btnVisTrigMissing',
      key: 'vis-btn-missing',
      badge: '마크 인식 실패',
      title: '❌ 정렬 마크 가려짐 / 유실 불량 촬영 (NG)',
      desc: '부품이 뒤집혔거나 마크가 지워져 카메라가 십자(+) 마크를 찾지 못할 때(ZNCC 점수 미달) 안전하게 걸러내는지 시험합니다.',
      tip: '일치율(ZNCC)이 70% 아래로 떨어지며 NG_LOW_SCORE 알람으로 분류됩니다.'
    },

    // --- Specific FDC Predictive Maintenance Buttons ---
    {
      selector: '#btnFdcNormalBatch',
      key: 'fdc-btn-normal',
      badge: '정상 데이터 추가',
      title: '⚙️ 정상 공정 데이터 6회 연속 기록',
      desc: '아무 이상 없이 부드럽게 가동된 정상 사이클 데이터 6건을 BangDB 히스토리안에 쌓아 관리도와 공정능력(Cpk)을 갱신합니다.',
      tip: '왼쪽 SPC 관리도 그래프에 하늘색 정상 점들이 추가되는 것을 확인해 보세요.'
    },
    {
      selector: '#btnFdcInjectTorque',
      key: 'fdc-btn-torque',
      badge: '윤활 부족 모의',
      title: '🔥 서보 모터 부하 토크 과부하 드리프트 주입',
      desc: '볼스크류에 구리스가 마르거나 이물이 끼어 모터가 점점 힘겹게 움직이는(토크 % 급상승) 고장 전조 증상을 시뮬레이션합니다.',
      tip: '설비 건강도(HEALTH %)가 급락하고 예지보전 알람(#4001)과 정비 권고 소견이 자동 생성됩니다.'
    },
    {
      selector: '#btnFdcInjectVib',
      key: 'fdc-btn-vib',
      badge: '베어링 마모 모의',
      title: '📳 본드헤드 베어링 마모 진동 이상 주입',
      desc: '고속으로 움직이는 헤드의 베어링에 유격이 생겨 미세 진동(g)과 정렬 오차가 함께 커지는 기계 노후화 현상을 재현합니다.',
      tip: '완전히 부서지기 전에 미리 부품을 교체하라고 알려주는 스마트 팩토리 핵심 기능입니다.'
    },
    {
      selector: '#btnFdcClearFaults',
      key: 'fdc-btn-clear',
      badge: '정비 완료 복구',
      title: '✅ 기구 윤활·베어링 정비 완료 (정상 기준선 회복)',
      desc: '주입했던 토크·진동 이상 원인을 정비 완료 처리하고, 알람 해제 및 설비 건강도 점수를 다시 정상(95~100%)으로 회복시킵니다.',
      tip: '과부하/진동 테스트 후 이 버튼을 누르면 설비가 다시 깨끗한 컨디션으로 돌아옵니다.'
    },

    // --- Specific Host SECS/GEM RCMD Buttons ---
    {
      selector: '[data-host-rcmd="PP-SELECT"]',
      key: 'rcmd-ppselect',
      badge: '서버 → 설비 레시피 지정',
      title: '🛰️ S2F41 PP-SELECT (원격 레시피 선택 명령)',
      desc: '공장 중앙 서버(MES)가 다음 생산할 제품의 레시피 이름(PPID)을 지정하여 설비의 레시피를 원격으로 자동 변경합니다.',
      tip: '설비가 정지/대기 중이고 [Online-Remote] 모드일 때만 안전하게 변경됩니다.'
    },
    {
      selector: '[data-host-rcmd="START"]',
      key: 'rcmd-start',
      badge: '서버 → 설비 원격 가동',
      title: '🛰️ S2F41 START (원격 자동생산 시작 명령)',
      desc: '현장 작업자가 손을 대지 않아도 공장 중앙 서버가 네트워크로 설비를 자동 준비(Reset)시키고 즉시 생산(Execute)을 시작시킵니다.',
      tip: '만약 왼쪽 모드를 [Online-Local]로 바꿔 놓으면 서버가 마음대로 켜지 못하도록 자동 거부(HCACK=0x02)합니다!'
    },
    {
      selector: '[data-host-rcmd="PAUSE"]',
      key: 'rcmd-pause',
      badge: '서버 → 설비 일시정지',
      title: '🛰️ S2F41 PAUSE (원격 일시정지 명령)',
      desc: '품질 이상이나 후공정 대기가 발생했을 때 중앙 서버가 가동 중인 설비를 원격으로 잠시 멈춥니다(HELD).',
      tip: '아래 콘솔창에 HOST->EQP S2F41 / EQP->HOST S2F42 응답 전문이 실시간으로 찍힙니다.'
    },
    {
      selector: '[data-host-rcmd="RESUME"]',
      key: 'rcmd-resume',
      badge: '서버 → 설비 운전재개',
      title: '🛰️ S2F41 RESUME (원격 운전 재개 명령)',
      desc: '일시정지(HELD) 상태인 설비를 중앙 서버 명령으로 다시 가동(EXECUTE)시킵니다.',
      tip: '무인 자동화(Lights-Out) 공장에서 물류 로봇과 연동할 때 쓰이는 실제 표준 명령입니다.'
    },
    {
      selector: '[data-host-rcmd="STOP"]',
      key: 'rcmd-stop',
      badge: '서버 → 설비 원격정지',
      title: '🛰️ S2F41 STOP (원격 생산 종료 명령)',
      desc: '중앙 서버에서 현재 작업을 종료시키고 설비를 정지(STOPPED) 상태로 전환합니다.',
      tip: '모든 원격 명령 이력은 [5. 감사 이력] 탭에도 투명하게 기록됩니다.'
    },

    // --- Touch HMI KPI Boxes ---
    {
      selector: '#hmiTactText',
      key: 'hmi-tact',
      badge: '부품 1개당 작업시간',
      title: '⏱️ 사이클 택트타임 (Tact Time, ms)',
      desc: '부품 1개를 집어서 정렬하고 조립을 마칠 때까지 걸린 시간(1000ms = 1초)입니다.',
      tip: '숫자가 작을수록 설비가 빠르게 생산하고 있다는 뜻입니다.'
    },
    {
      selector: '#hmiUphText',
      key: 'hmi-uph',
      badge: '시간당 생산능력',
      title: '🚀 예상 시간당 생산량 (UPH: Units Per Hour)',
      desc: '현재 속도로 1시간 동안 쉬지 않고 가동했을 때 만들 수 있는 총 제품 개수입니다.',
      tip: '택트타임이 1,800ms(1.8초)라면 1시간에 약 2,000개(2,000 UPH)를 생산할 수 있습니다.'
    },

    {
      selector: '.fault-toggle',
      key: 'fault-inject',
      badge: '모의 고장 시험',
      title: '🧪 안전 & 결함 주입 시뮬레이션 스위치',
      desc: '실제 장비를 망가뜨리지 않고도 안전문이 열리거나, 비상버튼이 눌리거나, 실린더 끼임·진공 누설·비전 불량이 발생한 상황을 인위적으로 만듭니다.',
      tip: '체크박스를 켜서 설비가 안전하게 멈추고 알람을 띄우는지 확인한 뒤, 체크를 끄고 [UNHOLD] 또는 [CLEAR]로 복구해 보세요!'
    },

    // --- Tab 2 Controls (Teaching, Force, Timing, Ladder, Interlock) ---
    {
      selector: '[data-jog-ax], [data-m-kind="AxisMoveNamed"]',
      key: 'jog-axis',
      badge: '수동 모터 이동',
      title: '🎯 지정 티칭 위치로 모터 수동 이동',
      desc: '해당 서보 모터를 등록된 목표 위치와 속도로 즉시 이동시켜 봅니다.',
      tip: '만약 Z축이 내려가 있는 상태에서 X축 이동을 누르면 충돌 방지 인터락이 작동해 이동을 안전하게 막아줍니다!'
    },
    {
      selector: '[data-teach-ax]',
      key: 'teach-pos',
      badge: '현재 위치 기억',
      title: '📌 티칭(Teach) — 현재 모터 위치 자동 입력',
      desc: '숫자를 일일이 타이핑할 필요 없이, 지금 모터가 서 있는 실제 위치 값을 이 목표 좌표 칸에 그대로 복사해 기록합니다.',
      tip: '티칭 후 상단 [저장 & 핫리로드]를 누르면 영구 저장됩니다.'
    },
    {
      selector: '[data-dev-id], [data-m-kind="Cylinder"], [data-m-kind="Vacuum"]',
      key: 'manual-dev',
      badge: '수동 밸브 조작',
      title: '🔧 공압 실린더 / 진공 흡착 노즐 수동 동작',
      desc: '자동운전을 돌리지 않고 개별 실린더를 전진·후진시키거나 진공 흡착·파기 밸브를 직접 켜고 끄며 기구 동작을 점검합니다.',
      tip: '동작시킬 때마다 바로 아래 [응답시간(ms)] 카드에 실제 센서 도달 시간이 자동으로 측정됩니다.'
    },
    {
      selector: '#actuatorTimingBox .axis-mini',
      key: 'act-timing',
      badge: '기구 속도 진단',
      title: '⏱️ 실린더·진공 센서 도달 응답시간 (ms)',
      desc: '솔레노이드 밸브에 신호를 준 순간부터 실제 끝단 리드센서(또는 진공 센서)가 켜질 때까지 걸린 시간(밀리초)입니다.',
      tip: '평소보다 숫자가 점점 커져 Sluggish(노랑)가 뜨면 공압 호스가 꺾였거나 실린더 패킹이 뻑뻑해졌다는 신호입니다.'
    },
    {
      selector: '[data-force-io]',
      key: 'io-force-btn',
      badge: '시운전 강제 신호',
      title: '⚡ I/O 강제 오버라이드 (Force 1 / 0 / 해제)',
      desc: '센서가 아직 연결되지 않았거나 배선을 점검할 때, 해당 입력(DI)이나 출력(DO)을 강제로 켜짐(1) 또는 꺼짐(0) 상태로 고정합니다.',
      tip: '강제 고정된 항목은 주황색 테두리로 표시되며, 테스트가 끝나면 [×] 또는 [전체 Force 해제]를 꼭 눌러 주세요.'
    },
    {
      selector: '#clearAllForcesBtn',
      key: 'clear-forces',
      badge: '시운전 안전 복귀',
      title: '🚨 전체 I/O 강제(Force) 일괄 안전 해제',
      desc: '시운전 테스트 중 강제로 켜거나 꺼 두었던 모든 I/O 신호들을 한 번에 해제하여 정상 센서 상태로 되돌립니다.',
      tip: '실제 자동 생산을 시작하기 전에는 항상 Force 개수가 (0)인지 확인하는 것이 안전합니다.'
    },
    {
      selector: '.ld-rung',
      key: 'ladder-rung',
      badge: '실시간 전기 회로도',
      title: '🔌 IEC 61131-3 실시간 비주얼 래더(LD) 안전 모니터',
      desc: '왼쪽 초록 전원선에서 시작해 각 안전 조건 접점(--| |--)을 거쳐 오른쪽 코일(SAFE PERMIT)까지 전기가 통하는지 실시간으로 보여줍니다.',
      tip: '초록색 칸은 조건 만족(정상), 빨간색 칸은 그 조건 때문에 장비 동작이 안전 차단되었음을 뜻하므로 고장 원인을 1초 만에 찾을 수 있습니다!'
    },
    {
      selector: '#interlockTable, #addInterlockBtn',
      key: 'interlock-crud',
      badge: '충돌·사고 원천방지',
      title: '🛡️ 3중 방어 선언형 안전 인터락 규칙 표',
      desc: '어떤 장치(보호 대상)가 움직이려 할 때 반드시 지켜져야 하는 안전 조건식(예: 안전문이 닫혀 있을 것, Z축이 위에 있을 것)을 설정합니다.',
      tip: '[L1 E-Stop]에 체크된 규칙이 깨지면 설비는 즉시 비상정지하여 작업자와 고가 부품을 보호합니다.'
    },

    // --- Tab 3 Controls ---
    {
      selector: '#refreshCodegenBtn, #codeFileTabs, #codeViewerContent',
      key: 'codegen-box',
      badge: '자동 프로그래밍',
      title: '💻 설비 모델 정적 검증 & C# 소스코드 자동 생성기',
      desc: '화면에서 만든 모터·센서·순서도 설정을 읽어 사람이 일일이 코딩할 필요 없이 깔끔한 표준 C# 클래스 파일들로 자동 번역해 줍니다.',
      tip: '오타나 존재하지 않는 센서 이름이 쓰였다면 상단 요약창에서 즉시 잡아줍니다.'
    },
    {
      selector: '#createSnapshotBtn, #snapshotSelect, #compareSnapshotBtn, #restoreSnapshotBtn, #semanticDiffTable, #unifiedDiffViewer',
      key: 'snapshot-diff',
      badge: '설정 타임머신',
      title: '🗂️ 버전 스냅샷 저장 · 변경점 비교(Diff) · 복원',
      desc: '설정이 잘 될 때 스냅샷(세이브 파일)으로 찍어 두면, 나중에 누가 어떤 숫자(티칭값·레시피·안전규칙)를 바꿨는지 빨강/초록으로 한눈에 비교하고 복원할 수 있습니다.',
      tip: '중요한 수치 튜닝을 시작하기 전 [+ 현재 버전 스냅샷 저장]을 눌러 두는 습관을 추천합니다.'
    },

    // --- Tab 4 Controls (Drivers, SDK, EtherCAT, OPC-UA, Bidirectional GEM) ---
    {
      selector: '.drv-card, #addDriverBtn',
      key: 'drv-card',
      badge: '장비 통신 연결',
      title: '🔌 실물 PLC · 모션보드 · 상위서버 통신 드라이버 카드',
      desc: '미쓰비시(MELSEC), 지멘스(S7), LS산전(XGT), 모드버스, 아진엑스텍, EtherCAT, SECS/GEM 등 산업용 통신 장치들의 송수신 상태(TX/RX)를 보여줍니다.',
      tip: '[Loopback]에 체크하면 실제 PLC 장비가 없는 사무실 PC에서도 가상 응답으로 완벽히 시운전할 수 있습니다.'
    },
    {
      selector: '#btnViewEtherCat, #sdkAdapterCards, #etherCatSlavesTable',
      key: 'ethercat-sdk',
      badge: '초고속 모터 통신망',
      title: '⛓️ 하드웨어 벤더 SDK & EtherCAT 슬레이브 체인 진단',
      desc: '실물 모션 DLL(AXL, ACS, TwinCAT) 연결 상태와, 하나의 랜선으로 직렬 연결된 서보 드라이브들의 동작 상태(OP = 정상 운전 가능) 및 실제 펄스 위치를 보여줍니다.',
      tip: 'WKC(Working Counter) 숫자가 기대치(예: 12/12)와 같으면 모든 드라이브가 통신 누락 없이 완벽히 응답 중이라는 뜻입니다.'
    },
    {
      selector: '#btnViewOpcUa, #opcUaNodesTable',
      key: 'opcua-view',
      badge: '표준 데이터 공유',
      title: '🌳 OPC-UA 실시간 데이터 노드 트리',
      desc: '공장 관제실 대시보드나 타사 설비가 우리 설비의 현재 상태·생산수량·모터 좌표를 표준 규격으로 읽어갈 수 있도록 공개된 실시간 변수 목록입니다.',
      tip: '자동운전을 켜면 실시간 값 열의 숫자들이 즉시 변하는 것을 볼 수 있습니다.'
    },
    {
      selector: '#btnViewGem, #secsGemConsole',
      key: 'gem-view',
      badge: '반도체·배터리 표준통신',
      title: '📡 양방향 SECS/GEM (HSMS / SML) 통신 관제 콘솔',
      desc: '반도체·디스플레이·이차전지 공장의 중앙 컴퓨터(MES/EAP)와 설비가 주고받는 국제 표준 메시지(SML)를 실시간으로 기록합니다.',
      tip: '[EQP->HOST]는 설비가 서버에 보고한 메시지, [HOST->EQP]는 서버가 설비에 내린 명령입니다.'
    },
    {
      selector: '#gemControlStateSelect',
      key: 'gem-ctrl-state',
      badge: '원격 제어 스위치',
      title: '🎛️ GEM 제어 상태 (Online-Remote / Local / Offline)',
      desc: '중앙 서버의 원격 조종 허용 여부를 결정합니다. Online-Remote만 원격 시작이 가능하며, Online-Local로 바꾸면 현장 작업자 안전을 위해 중앙 서버의 시작 명령을 자동 거부(HCACK=0x02)합니다!',
      tip: 'Online-Local로 바꾼 뒤 옆의 [S2F41 START]를 눌러 서버 명령이 안전하게 거부되는지 직접 시험해 보세요.'
    },
    {
      selector: '[data-host-rcmd]',
      key: 'gem-host-rcmd',
      badge: '중앙서버 원격명령',
      title: '🛰️ MES 호스트 원격 명령 (S2F41 RCMD) 시뮬레이터',
      desc: '공장 중앙 서버가 이 설비에게 원격으로 레시피를 바꾸라고 하거나(PP-SELECT), 생산을 시작(START)·일시정지(PAUSE)·재개(RESUME)·정지(STOP)하라고 지시하는 기능입니다.',
      tip: 'Online-Remote 상태에서는 사람이 직접 START를 누르지 않아도 이 원격 명령만으로 설비가 즉시 가동됩니다!'
    },
    {
      selector: '#btnHostDownloadS7F3',
      key: 'gem-s7f3',
      badge: '원격 레시피 배포',
      title: '📥 호스트 레시피 자동 다운로드 (S7F3 / S7F4)',
      desc: '중앙 서버에서 새로 만든 제품 가공 조건표(레시피)를 네트워크로 설비에 전송하여 즉시 등록하고 선택합니다.',
      tip: '다운로드 성공 시 상단 레시피 선택창에도 새 레시피가 자동으로 추가됩니다.'
    },
    {
      selector: '[data-gem-test]',
      key: 'gem-manual-msg',
      badge: '통신 수동 점검',
      title: '📨 SECS/GEM 표준 메시지 수동 송신 테스트',
      desc: 'S1F1(통신 연결 생존 확인), S6F11(현재 설비 상태 이벤트 보고), S7F19(설비에 저장된 전체 레시피 목록 조회) 메시지를 즉시 주고받아 통신을 점검합니다.',
      tip: '버튼을 누른 뒤 [양방향 SECS/GEM 관제] 창을 열면 방금 오고 간 전문 내용을 확인할 수 있습니다.'
    },

    // --- Tab 5, 6, 7 Controls ---
    {
      selector: 'a[href="/api/audit/export.csv"], #auditHistoryTable',
      key: 'audit-table',
      badge: '변경불가 감사장부',
      title: '📜 영구 감사(Audit) 이력 저장소 및 CSV 다운로드',
      desc: '로그인, 설정 변경, 원격 명령, 알람 발생, Lot 완료 등 모든 중요 사건이 시간순으로 디스크에 영구 기록됩니다.',
      tip: '우측 상단 [CSV 리포트 다운로드]를 누르면 엑셀에서 바로 열어 보고서로 쓸 수 있습니다.'
    },
    {
      selector: '#runFatSuiteBtn, a[href="/api/scenarios/report.md"], #fatResultsTable',
      key: 'fat-suite',
      badge: '원클릭 자동 품질인증',
      title: '✅ 출하 전 자동 시운전 검증 (FAT Qualification)',
      desc: '별도의 안전한 가상 공간에서 ①비상정지 ②Z축 충돌방지 ③안전도어 개방 ④실린더 끼임 복구 ⑤연속 Lot 완주 등 6가지 핵심 시험을 초고속으로 자동 수행합니다.',
      tip: '설비 로직을 수정한 뒤 이 버튼을 눌러 6/6 PASS가 뜨면 안심하고 현장에 배포할 수 있습니다!'
    },
    {
      selector: '#oscilloscopeCanvas, #scopeFreezeBtn, #scopeClearBtn, a[href="/api/trace/export.csv"]',
      key: 'dso-scope',
      badge: '0.01초 정밀 파형',
      title: '📈 100Hz 디지털 오실로스코프 (모션 · 속도 · 진공 파형)',
      desc: '눈으로 따라가기 힘든 빠른 모터 위치(하늘/주황), 이동 속도(초록), 노즐 진공압(보라) 변화를 실시간 그래프로 보여줍니다.',
      tip: '자동운전 중 원하는 순간에 [⏸ 파형 홀드(Freeze)]를 누르면 화면을 멈춰 놓고 정밀하게 살펴볼 수 있습니다.'
    },
    {
      selector: '#stepBottleneckContainer',
      key: 'bottleneck-prof',
      badge: '생산속도 향상 비결',
      title: '🏎️ 유닛 스텝별 소요 시간 & 병목(Bottleneck) 분석기',
      desc: '자동운전 중 어느 동작 단계에서 가장 시간을 오래 쓰는지 평균·최대 시간을 재서 1위([병목 #1])부터 순서대로 정렬해 보여줍니다.',
      tip: '시간당 생산량(UPH)을 높이고 싶다면 [병목 #1]로 표시된 단계의 모터 속도나 대기시간을 우선 줄여 보세요!'
    },

    // --- Tab 8 Controls (Vision & Calibration) ---
    {
      selector: '#visionLiveImg, #visionYieldBadge, #visionMetricsGrid',
      key: 'vision-hud',
      badge: '초정밀 카메라 검사',
      title: '📷 서브픽셀 비전 정렬 카메라 & 오차 측정기',
      desc: '부품 위의 십자(+) 정렬 마크 두 개를 찾아 기준 위치에서 얼마나 옆으로 밀렸는지(ΔX, ΔY)와 회전했는지(Δθ)를 0.001mm 단위로 계산합니다.',
      tip: 'ZNCC 일치율은 마크 모양이 기준과 얼마나 또렷이 일치하는지(70% 이상 정상)를 뜻합니다.'
    },
    {
      selector: '#btnVisTrigOk, #btnVisTrigOffset, #btnVisTrigOutTol, #btnVisTrigDefect, #btnVisTrigMissing',
      key: 'vision-triggers',
      badge: '카메라 모의 촬영',
      title: '📸 상황별 비전 검사 수동 촬영 테스트',
      desc: '정상 부품 촬영(OK), 살짝 틀어진 부품 보정 촬영, 허용치를 넘은 불량(NG), 표면에 흠집/이물이 묻은 불량, 마크가 가려진 불량을 즉시 재현해 봅니다.',
      tip: 'NG 버튼을 누르면 불량 표시가 그려진 사진이 아래 아카이브 목록에 자동으로 영구 저장됩니다.'
    },
    {
      selector: '#visionArchiveTable',
      key: 'vision-archive',
      badge: '불량 증거 사진첩',
      title: '🖼️ 비전 검사 및 불량(NG) 이미지 디스크 아카이브',
      desc: '검사 당시의 판정 결과와 실제 촬영 이미지가 파일로 보관된 목록입니다.',
      tip: '[🖼️ BMP 열기] 버튼을 누르면 그 당시 찍혔던 불량 사진을 위쪽 카메라 화면에 다시 띄워 원인을 분석할 수 있습니다.'
    },
    {
      selector: '#calPointsTable, #btnAddCalPoint, #btnSolveCalibration, #btnResetCalibration, #calMatrixViewer',
      key: 'vision-cal',
      badge: '픽셀 ↔ 실제거리 변환',
      title: '📏 Hand-Eye 카메라 좌표계 캘리브레이터',
      desc: '카메라가 비스듬히 달렸거나 배율이 달라도, 3개 이상의 기준점(픽셀 좌표 ↔ 실제 모터 mm 좌표)만 입력하면 변환 공식을 자동으로 계산해 맞추어 줍니다.',
      tip: '계산 후 RMS 잔차가 0.01mm 이하(초록색)이면 매우 정밀하게 보정된 상태입니다.'
    },

    // --- Tab 9 Controls (BangDB, SPC, FDC) ---
    {
      selector: '#btnBangDbConsole',
      key: 'bangdb-console-btn',
      badge: '실시간 DB 탐색기',
      title: '🌐 내장 BangDB 웹 콘솔 & BangDB Manager 연동',
      desc: '설비 이력이 저장되는 BangDB(knoxxr/bangdb)의 내장 SQL 웹 콘솔을 새 탭으로 열어 cycle_spc_samples, lot_summaries, fdc_anomaly_events 테이블을 직접 조회합니다.',
      tip: 'BangDB Manager 앱에서도 동일한 주소(http://127.0.0.1:18080 또는 bangdb://127.0.0.1:7432)로 즉시 연결됩니다!'
    },
    {
      selector: '#spcParamSelect, #spcKpiCards, #spcChartCanvas, #spcNelsonBox, #bangDbLotsTable, a[href="/api/analytics/spc/export.csv"]',
      key: 'spc-chart',
      badge: '품질 안정성 성적표',
      title: '📉 BangDB 기반 SPC 공정 능력 지수 (Cp / Cpk) & 관리도',
      desc: 'BangDB에 기록된 생산 품질 데이터가 빨간 규격 한계선(USL/LSL) 안에서 한쪽으로 치우치지 않고 얼마나 고르게 찍히고 있는지 분석합니다.',
      tip: '핵심 지표인 Cpk가 1.33 이상이면 불량이 거의 나지 않는 우수 등급, 1.0 미만이면 공정 점검이 필요한 상태입니다!'
    },
    {
      selector: '#btnFdcNormalBatch, #btnFdcInjectTorque, #btnFdcInjectVib, #btnFdcClearFaults, #fdcChannelsContainer, #fdcAnomaliesTable',
      key: 'fdc-box',
      badge: '고장 전 사전 감지',
      title: '🩺 FDC 실시간 예지보전 (모터 토크 · 베어링 진동 감시)',
      desc: '설비가 완전히 멈추기 전에 모터 부하가 무거워지거나 미세 진동이 커지는 추세(EWMA / Z-Score)를 포착해 사전 정비 알람(#4001)을 띄웁니다.',
      tip: '[🔥 서보 토크 과부하]를 누르면 건강 점수가 떨어지고 이상 진단 소견이 기록되며, [✅ 기구 정비 복구]를 누르면 정상으로 회복됩니다.'
    },

    // --- Tab 10 Controls (Wafer/Tray Map, OEE, SOP) ---
    {
      selector: '.die-cell, #waferMapGrid',
      key: 'wafer-die',
      badge: '클릭하여 상세/건너뛰기',
      title: '💎 2D 웨이퍼 / 배터리 셀 트레이 위치별 빈 맵 (Bin Map)',
      desc: '전체 기판에서 어느 위치가 작업 중(파랑 ▶), 양품 완료(초록 OK), 불량(빨강 NG), 작업 제외(회색 SKP)인지 실제 배치 모양 그대로 보여줍니다.',
      tip: '아무 칸이나 마우스로 클릭해 보세요! 해당 칸의 정밀 오차를 아래에 보여주고, 아직 작업 전인 칸은 건너뛰기(Skip)로 바꿀 수 있습니다.'
    },
    {
      selector: '#btnResetWaferMap, a[href="/api/production/wafermap/export.xml"]',
      key: 'wafer-actions',
      badge: '새 자재 & 표준파일',
      title: '📥 신규 웨이퍼 로드 & SEMI E142 표준 XML 맵 추출',
      desc: '새 웨이퍼(또는 트레이)로 지도를 깨끗이 초기화하거나, 다음 후공정 장비가 불량 위치를 그대로 이어받아 쓸 수 있도록 국제 표준 파일(SEMI E142 XML)로 내려받습니다.',
      tip: '상단 템플릿을 [이차전지]로 바꾸면 원형 웨이퍼가 사각형 48셀 배터리 트레이 지도로 자동 변경됩니다!'
    },
    {
      selector: '#oeeKpiCards, #e10StackBar, #e10LegendBox, #btnResetOeeShift',
      key: 'oee-ram',
      badge: '공장 핵심 성과지표',
      title: '🏆 SEMI E10 설비 시간 분석 & OEE · MTBF / MTTR',
      desc: 'OEE = 가동률(멈추지 않은 비율) × 성능효율(제 속도로 돈 비율) × 양품률(불량 없는 비율)입니다. MTBF는 고장 없이 잘 돈 평균 시간, MTTR은 고장 났을 때 수리에 걸린 평균 시간입니다.',
      tip: '색상 막대에 마우스를 올리면 생산(초록)·대기(하늘)·시운전(보라)·계획정지(주황)·고장정지(빨강) 시간 비율을 한눈에 볼 수 있습니다.'
    },
    {
      selector: '#sopChecklistContainer, .sop-card',
      key: 'sop-guide',
      badge: '초보자 알람 해결사',
      title: '📋 현장 표준 고장 조치 매뉴얼 (SOP 체크리스트)',
      desc: '설비에 알람이 발생하면 해당 알람 코드에 맞는 안전 주의사항(LOTO)과 1→2→3단계 복구 방법이 자동으로 펼쳐집니다.',
      tip: '숙련 엔지니어가 옆에 없어도 화면에 적힌 순서대로만 확인하고 조치하면 누구나 안전하게 설비를 복구할 수 있습니다.'
    },

    // --- Tab 11 Controls (SEMI E84 OHT/AGV & Multi-Cell Fleet Line Control) ---
    {
      selector: '#btnE84Load, #hmiE84LoadBtn',
      key: 'e84-load',
      badge: 'SEMI E84 반입',
      title: '📥 OHT / AGV 무인 반송차 캐리어 자동 반입 (Load)',
      desc: '천장 레일(OHT)이나 바닥 무인차(AGV)가 설비 로드포트(LP1)와 8핀 광통신(CS_0→VALID→L_REQ→TR_REQ→READY→BUSY→COMPT)을 주고받으며 새 웨이퍼 통(FOUP)이나 배터리 트레이를 안전하게 내려놓습니다.',
      tip: '[반입 완료 시 자동 LOT 기동]이 켜져 있으면 자재가 안착되는 즉시 웨이퍼맵이 초기화되고 설비가 자동으로 생산(EXECUTE)을 시작합니다!'
    },
    {
      selector: '#btnE84Unload, #hmiE84UnloadBtn',
      key: 'e84-unload',
      badge: 'SEMI E84 반출',
      title: '📤 작업 완료 캐리어 자동 반출 (Unload)',
      desc: '가공이 끝난 캐리어(FOUP/트레이)를 무인 반송차가 호이스트(승강 벨트)로 들어 올려 다음 공정 설비나 스토커(Stocker)로 실어 나릅니다.',
      tip: '반출이 끝나면 로드포트 상태가 [EMPTY(비어 있음)]로 바뀌며 다음 새 자재를 받을 준비를 마칩니다.'
    },
    {
      selector: '#btnE84Curtain',
      key: 'e84-curtain',
      badge: '광학 안전 인터락',
      title: '🚧 로드포트 광학 안전 커튼(Light Curtain) 침입 시험 (#5002)',
      desc: 'OHT 호이스트가 위에서 내려오는 도중 작업자의 손이나 신체가 로드포트 입구 적외선 센서 장막에 닿았을 때의 비상 안전 차단을 시험합니다.',
      tip: '침입 즉시 설비가 ES=0, HO_AVBL=0 신호를 끊어 호이스트 낙하를 막고 #5002 알람을 발생시킵니다. 다시 눌러 커튼을 해제한 뒤 [🔄 포트 리셋]으로 복구하세요.'
    },
    {
      selector: '#btnE84TpFault',
      key: 'e84-tp-fault',
      badge: 'TP1~TP5 감시 타이머',
      title: '⏱️ SEMI E84 TP 응답 지연 타임아웃 시험 (#5001)',
      desc: '광통신 센서 먼지 오염이나 반송차 정지로 약속된 시간(기본 2초) 안에 다음 응답 신호(TR_REQ 등)가 안 올 때 무한 대기에 빠지지 않고 #5001 타임아웃 알람을 띄우는지 검증합니다.',
      tip: '버튼을 켜둔 채 [📥 캐리어 자동 반입]을 누르면 TP1 타이머가 2000ms를 초과하는 순간 안전 차단되는 모습을 파형으로 볼 수 있습니다.'
    },
    {
      selector: '#btnE84Reset',
      key: 'e84-reset',
      badge: '포트 복구',
      title: '🔄 E84 로드포트 에러 해제 및 PIO 초기화',
      desc: 'TP 타임아웃(#5001)이나 광학 안전 커튼 침입(#5002)으로 잠긴 로드포트 신호를 초기 대기 상태(HO_AVBL=1, ES=1)로 복구합니다.',
      tip: '안전 커튼 침입이나 비상정지(E-Stop)가 아직 켜져 있으면 안전을 위해 리셋이 거부됩니다. 원인을 먼저 해제하세요.'
    },
    {
      selector: '#chkE84AutoLot, label:has(#chkE84AutoLot)',
      key: 'e84-autolot',
      badge: '무인 자동화(Lights-Out)',
      title: '🚀 캐리어 반입 완료 시 자동 LOT 기동 & SECS/GEM 보고',
      desc: '켜두면 OHT/AGV가 새 자재를 내려놓자마자 상위 MES 서버에 반입 완료 이벤트(CEID 8701)를 보고하고, 사람 손길 없이 설비가 스스로 원점 확인 후 생산을 시작합니다.',
      tip: '실제 무인 반도체 팹(Lights-Out Fab)이 24시간 사람 없이 돌아가는 핵심 연결 고리입니다.'
    },
    {
      selector: '#e84HoistBox, #hmiCarrierChip',
      key: 'e84-hoist-box',
      key_alt: 'carrier-chip',
      badge: '실시간 반송 애니메이션',
      title: '📦 OHT 호이스트 / AGV 포크 및 로드포트(LP1) 상태 모니터',
      desc: '무인 반송차에서 캐리어가 내려오고 올라가는 승강 진행률(%)과 현재 안착된 자재 번호(FOUP/TRAY ID), 광학 안전 커튼 상태를 실시간으로 보여줍니다.',
      tip: '초록색 안전 커튼이 빨간색(TRIPPED)으로 바뀌면 반송차 접근이 물리적으로 차단됩니다.'
    },
    {
      selector: '#e84ActivePins, #e84PassivePins, .pio-pin',
      key: 'e84-pio-pins',
      badge: '클릭하여 수동 신호 인가',
      title: '🔌 SEMI E84 8핀 광통신(Parallel I/O) 실시간 비트맵',
      desc: '왼쪽 Active 핀(CS_0, VALID, TR_REQ, BUSY, COMPT)은 반송차가 설비로 보내는 신호이고, 오른쪽 Passive 핀(L_REQ, U_REQ, READY, HO_AVBL, ES)은 설비가 반송차로 답장하는 신호입니다.',
      tip: '시운전 엔지니어는 왼쪽 Active 핀을 마우스로 직접 클릭해 반송차 없이도 핀별 배선과 설비 응답을 수동으로 테스트할 수 있습니다!'
    },
    {
      selector: '#e84WaveformCanvas',
      key: 'e84-waveform',
      badge: '10채널 로직 애널라이저',
      title: '📈 SEMI E84 실시간 디지털 타이밍 파형 (Logic Analyzer)',
      desc: '10개 광통신 신호가 0(꺼짐)과 1(켜짐)로 바뀌는 시간 순서(CS_0→VALID→L_REQ→TR_REQ→READY→BUSY→COMPT)를 오실로스코프처럼 한눈에 그려줍니다.',
      tip: '현장에서 반송 사고가 났을 때 "반송차가 늦게 줬는지, 설비가 응답을 안 했는지"를 0.01초 단위로 판별하는 핵심 진단 화면입니다.'
    },
    {
      selector: '#fleetKpiCards, #fleetBottleneckBox',
      key: 'fleet-toc',
      badge: '제약이론(TOC) 병목 진단',
      title: '🎯 라인 종합 산출량(Line UPH) · 균형률(LOB) · 병목 설비 진단',
      desc: '직렬로 연결된 공장 라인의 전체 생산 속도는 "가장 느린 설비(병목·Bottleneck)"에 의해 결정됩니다. 라인 균형률(LOB %)이 높을수록 설비 간 놀거나 밀리는 낭비가 적다는 뜻입니다.',
      tip: '주황색 병목 경보 박스에서 현재 어느 호기가 전체 물량을 깎아먹고 있는지와 예상 개선 효과를 즉시 확인하세요.'
    },
    {
      selector: '#amhsRailTrack',
      key: 'amhs-rail',
      badge: '실시간 반송 궤도',
      title: '🚝 천장 OHT / 바닥 AGV 베이(Bay) 순환 궤도 트래커',
      desc: 'CELL-01부터 CELL-04 및 스토커 사이를 순환하며 자재를 나르는 무인 반송차들의 실시간 위치와 적재 자재를 보여줍니다.',
      tip: 'E84 반입/반출을 실행하면 1번 반송차가 CELL-02(40% 지점) 로드포트 바로 위에 정차해 자재를 주고받는 모습을 볼 수 있습니다.'
    },
    {
      selector: '#btnFleetStartAll, #btnFleetHoldAll, #btnFleetUnholdAll, #btnFleetResetAll, #btnFleetSyncRecipe',
      key: 'fleet-broadcast',
      badge: '라인 전체 동시 제어',
      title: '📡 멀티설비(CELL-01 ~ 04) 라인 일괄 운전 & 레시피 동기화',
      desc: '설비 한 대씩 찾아다니며 누를 필요 없이, 베이(Bay) 내 4대 설비 전체를 동시에 가동(START)·일시정지(HOLD)·복구(UNHOLD)하거나 현재 표준 레시피를 전 호기에 일괄 배포합니다.',
      tip: '제품 모델이 바뀔 때 [📋 전 설비 레시피 동기화] 한 번이면 작업자의 레시피 오선택 사고를 원천 차단할 수 있습니다.'
    },
    {
      selector: '#btnFleetInjectDown, #btnFleetClearDown',
      key: 'fleet-peer-fault',
      badge: '라인 연쇄 파급 시험',
      title: '⚡ 후단 설비(CELL-03) 돌발 고장 주입 및 라인 병목 전이 시험',
      desc: '뒤쪽 공정(3호기 와이어 본더)에 서보 과부하 고장(UDT)이 났을 때, 앞 공정 물량이 막히면서 전체 라인 산출량(Line UPH)이 0으로 떨어지고 병목 지점이 3호기로 즉시 이동하는지 검증합니다.',
      tip: '시험 후 [✅ 후단 고장 복구]를 누르면 3호기 알람이 해제되고 전체 인라인 물류 흐름이 정상 복원됩니다.'
    },
    {
      selector: '.fleet-cell-card, #fleetCellsGrid',
      key: 'fleet-cell-card',
      badge: '호기별 디지털 트윈',
      title: '🏭 인라인 공정 호기별 실시간 상태 카드 (CELL-01 ~ CELL-04)',
      desc: '전단 공급(1호기) → 현재 메인 제어 설비(2호기 LIVE) → 후단 접합(3호기) → 최종 검사(4호기)의 택트타임, 시간당 생산량(UPH), 재공품(WIP), OEE, 예지보전 건강도를 나란히 비교합니다.',
      tip: '하늘색 테두리(LIVE KERNEL)가 현재 Studio와 연결된 실제 물리 커널 설비이며, 주황색 테두리(🎯 BOTTLENECK)가 현재 라인에서 가장 느린 병목 호기입니다.'
    },

    // --- Tab 12 Controls (RFID/S3F17 Genealogy, R2R Closed-Loop APC & 3D Blackbox Flight Recorder) ---
    {
      selector: '#btnRfidScanNormal, #btnRfidScanCrossSlot',
      key: 'rfid-scan',
      badge: 'SEMI E87/E99 자재 검수',
      title: '📡 로드포트 RFID 태그 판독 & 25슬롯 광학 매핑 스캔',
      desc: '새로 도착한 웨이퍼 통(FOUP)이나 배터리 트레이의 무선 칩(RFID)을 읽고, 레이저 센서로 25개 칸에 자재가 비스듬히 겹쳐 꽂히지 않았는지(Cross-Slot) 검사합니다.',
      tip: '[⚠️ 슬롯 #7 교차 적재 시험]을 누르면 7번 칸이 비스듬히 꽂힌 위험 상황을 재현하여 #6001 알람과 함께 설비 가동(START)을 원천 차단합니다!'
    },
    {
      selector: '#btnHostS3F17Proceed, #btnHostS3F17Cancel',
      key: 'host-s3f17',
      badge: 'MES 작업 착공 승인',
      title: '✅ SECS/GEM S3F17 호스트 캐리어 착공 승인 / 취소',
      desc: '공장 중앙 컴퓨터(MES)가 캐리어 번호와 슬롯맵을 대조한 뒤 "이 자재를 가공해도 좋다(ProceedWithCarrier)" 또는 "보류 자재니 멈춰라(CancelCarrier)"고 내리는 공식 지령입니다.',
      tip: '교차 적재(Cross-Slot) 불량이 있는 상태에서는 호스트가 승인을 보내도 설비가 안전을 위해 스스로 거부(CAACK=0x03)합니다.'
    },
    {
      selector: '#rfidSlotMapGrid, .slot-pill, #rfidMetaBar',
      key: 'slotmap-bar',
      badge: '25슬롯 적재 상태',
      title: '🗂️ 캐리어 RFID 정보 & 25-슬롯 광학 매퍼 시각화 바',
      desc: '1번부터 25번 슬롯까지 자재 유무를 보여줍니다. 초록색은 정상 적재, 회색은 빈 칸, 빨간색 점멸(X)은 두 칸에 걸쳐 비스듬히 꽂힌 위험 불량(Cross-Slot)입니다.',
      tip: '로봇 팔이 비스듬한 웨이퍼를 꺼내려다 수천만 원어치 웨이퍼가 연쇄 파손되는 사고를 막아주는 필수 안전장치입니다.'
    },
    {
      selector: '#genealogySearchInput, #btnGenealogySearch, #genealogyTable, a[href="/api/traceability/genealogy/export.csv"]',
      key: 'unit-genealogy',
      badge: 'BangDB 전수 출생기록부',
      title: '🧬 단품 바코드 1:1 역추적 (Lot Genealogy / e-DHR)',
      desc: '생산된 개별 칩·배터리 셀 하나하나마다 고유 시리얼 번호를 부여하고, 어느 캐리어 몇 번 좌표에서 어떤 레시피·비전 오차·R2R 보정·진공압으로 만들어졌는지 BangDB에 영구 보존합니다.',
      tip: '나중에 특정 셀이나 칩에 문제가 생겼을 때 시리얼 번호만 검색하면 당시 설비 상태 전체를 0.01초 만에 역추적할 수 있습니다.'
    },
    {
      selector: '#chkR2REnabled, #btnR2RToggleDrift, #btnR2RSimBatch, #btnR2RReset, #inpR2RLambda, #inpR2RClamp',
      key: 'r2r-controls',
      badge: '폐루프 지능형 보정',
      title: '🎯 Run-to-Run (R2R) EWMA 자동 오프셋 보정 제어기 (APC)',
      desc: '장비가 오래 돌면 모터와 헤드가 따뜻해지면서 열팽창으로 조금씩 위치가 틀어집니다(열변위). R2R 제어기는 직전 비전 검사 오차를 보고 다음 작업 위치를 마이크로미터(1/1000mm) 단위로 자동 반대방향 보정합니다.',
      tip: '[⚡ 6사이클 연속 드리프트 시험]을 눌러보세요! APC를 켰을 때와 껐을 때 잔류 오차 차이가 극명하게 비교됩니다.'
    },
    {
      selector: '#r2rKpiCards, #r2rTrendCanvas',
      key: 'r2r-chart',
      badge: '미보정 vs 보정 비교',
      title: '📉 열변위 미보정 오차(주황 점선) vs R2R 보정 후 잔차(초록 실선)',
      desc: '주황색 점선은 보정을 안 했을 때 열팽창으로 점점 커지는 오차이고, 초록색 실선은 R2R 제어기가 실시간으로 눌러 잡은 실제 최종 오차입니다.',
      tip: '보정 요구량이 빨간 점선(Clamp 가드밴드)을 넘어가면 기구 충돌 방지를 위해 #6002 정비 경고를 띄웁니다.'
    },
    {
      selector: '#blackboxIncidentSelect, #btnBlackboxFreezeNow, #btnBlackboxPlayPause, #btnBlackboxJumpZero',
      key: 'blackbox-controls',
      badge: '무인 야간 사고 판독기',
      title: '📼 설비 사고 블랙박스 캡슐 선택 & 0.2배속 슬로모션 재생',
      desc: '자동차 블랙박스처럼 평소 50Hz(0.02초 간격)로 설비 움직임을 계속 돌돌 말며 기록하다가, 알람이나 비상정지가 터지는 순간 직전 3초~직후 0.3초를 영구 캡슐로 딱 얼려 보존합니다.',
      tip: '새벽 무인 가동 중 멈춘 설비도 아침에 출근해 [▶ 슬로모션 재생]만 누르면 무슨 일이 있었는지 그대로 재현됩니다!'
    },
    {
      selector: '#blackboxScrubberBox, #blackboxTimelineSlider, #blackboxFrameInspector',
      key: 'blackbox-scrubber',
      badge: '50Hz 타임머신 리플레이',
      title: '⏪ 블랙박스 타임라인 슬라이더 & 50Hz 프레임 정밀 분석창',
      desc: '슬라이더를 좌우로 움직이면 사고 발생 전(-ms) → 알람 순간(t = 0.0ms 💥) → 정지 직후(+ms)의 전 서보축 위치, 공압 실린더·진공 상태, 센서(DI/DO) 및 병렬 유닛 스텝이 20ms 단위로 복원됩니다.',
      tip: '어떤 기구 구성의 설비라도 하드코딩 없이 모든 축·디바이스 데이터를 프레임별로 역추적할 수 있습니다.'
    },

    // --- CC-Link IE · DeviceNet · PROFINET IO · FANUC FOCAS2 Diagnostics ---
    {
      selector: '#btnViewIndNet',
      key: 'btn-view-indnet',
      badge: '산업용 필드버스 & CNC',
      title: '🌐 CC-Link IE · DeviceNet · PROFINET · FANUC FOCAS 통합 진단창',
      desc: '현장 설비에서 가장 많이 쓰이는 3대 리모트 필드버스(CC-Link, DeviceNet, PROFINET)와 화낙(FANUC) CNC 가공기 제어 프로토콜의 실시간 프레임·국번·스핀들 상태를 한눈에 점검합니다.',
      tip: '클릭하면 우측 패널이 4대 프로토콜 실시간 상태 모니터로 전환됩니다.'
    },
    {
      selector: '#focasCncHud',
      key: 'focas-cnc-hud',
      badge: '화낙 CNC 프로토콜',
      title: '⚙️ FANUC FOCAS2 이더넷 CNC 관제 (TCP Port 8193 · 0xA0A0A0A0)',
      desc: '웨이퍼 다이싱 쏘, 그라인더, 배터리 케이싱 가공기 등에 탑재되는 화낙(FANUC) CNC의 현재 가공 프로그램(O번호), 절대좌표(X/Y/Z 0.001mm), 주축 회전수(RPM)·부하율, PMC 래더(G/R 영역)를 실시간 수집합니다.',
      tip: '비상정지(EMO)가 걸리면 CNC의 *ESP(G0008.4) 신호도 즉시 0으로 떨어지며 스핀들이 정지합니다.'
    },
    {
      selector: '#profinetSlotsTable',
      key: 'profinet-slots-table',
      badge: '초고속 실시간 이더넷',
      title: '⚡ PROFINET IO RT_CLASS_1 슬롯·서브슬롯 진단 (EtherType 0x8892)',
      desc: '지멘스 ET200SP 등 유럽 표준 분산 I/O와 SINAMICS 서보 드라이브가 1ms 단위로 주고받는 정주기 프레임(FrameID 0x8000)과 각 모듈의 데이터 건강 상태(IOPS=0x80 GOOD)를 보여줍니다.',
      tip: '배선이 빠지거나 모듈 전원이 꺼지면 해당 슬롯의 IOPS 품질 배지가 즉시 불량(BAD)으로 바뀝니다.'
    },
    {
      selector: '#ccLinkStationsTable',
      key: 'cclink-stations-table',
      badge: '미쓰비시/CLPA 표준',
      title: '🔗 CC-Link IE Field Basic 리모트 국번(Station) 링크 모니터 (UDP 61450)',
      desc: '아시아 반도체·배터리 장비의 주력 필드버스인 CC-Link의 리모트 입출력 국(Station #1~#4)별 비트 출력(RY), 비트 입력(RX), 워드 레지스터(RWw/RWr) 순환 데이터를 표시합니다.',
      tip: '별도 전용 보드 없이 일반 표준 이더넷 포트(UDP 61450, SLMP 0x0E00)로 그대로 연결할 수 있습니다.'
    },
    {
      selector: '#deviceNetNodesTable',
      key: 'devicenet-nodes-table',
      badge: 'ODVA CAN 필드버스',
      title: '🔌 ODVA DeviceNet 스캐너 MAC 노드 테이블 (CAN 11-bit ID · CIP)',
      desc: '공압 솔레노이드 밸브 매니폴드, 포토센서 터미널, 레이저 변위 센서 등을 MAC 주소(0~63번)로 묶어 Group 2 Poll I/O 및 CIP Explicit 메시지(Assembly 100/150)로 제어하는 현황입니다.',
      tip: '노이즈에 강한 CAN 버스 기반으로 수십 개의 말단 밸브와 센서를 굵은 케이블 하나로 깔끔하게 배선할 때 쓰입니다.'
    },

    // --- Tab 13: 7-Segment S-Curve Motion & Ubuntu Server RT / Watchdog ---
    {
      selector: '#scurveParamControls, #btnScurvePresetFull, #btnScurvePresetMicro, #btnScurveCompute',
      key: 'scurve-params',
      badge: '무진동 모션 설정',
      title: '🎛️ 7구간 S-Curve 목표 거리 · 최고속도 · 가속도 · 저크(Jerk) 입력',
      desc: '엘리베이터가 출발·도착할 때 속도를 스르륵 부드럽게 올리고 줄이듯, 가속도의 변화율(Jerk, mm/s³)에 제한을 걸어 기계가 덜컥거리지 않게 설정합니다.',
      tip: '[🎯 360mm 풀스트로크]와 [🔬 5mm 미세스텝] 프리셋 버튼을 눌러 긴 이동과 짧은 이동의 파형 차이를 바로 비교해 보세요!'
    },
    {
      selector: '#scurveKpiCards, #scurveRegimeBadge',
      key: 'scurve-kpis',
      badge: '진동 억제 효과',
      title: '📉 사다리꼴(Trapezoid) 대비 도달 시간 & 잔류 진동 저감률 비교',
      desc: '일반 사다리꼴 가감속보다 불과 수십 밀리초(ms)만 더 쓰면서도, 멈춘 직후 본드헤드가 부르르 떠는 잔류 진동을 60~90% 이상 획기적으로 줄여 전체 생산 속도(UPH)를 오히려 높여줍니다.',
      tip: '진동이 줄어들면 모터가 멈춘 뒤 카메라가 흔들림이 가라앉기를 기다리는 안정화 대기 시간(Settling Time)을 대폭 단축할 수 있습니다.'
    },
    {
      selector: '#scurveChartCanvas',
      key: 'scurve-canvas',
      badge: '4채널 동기 파형',
      title: '📈 7구간(S1~S7) 위치 · 속도 · 가속도 · 저크(Jerk) 정밀 파형도',
      desc: '위에서부터 순서대로 위치(하늘색), 속도(초록색), 가속도(보라색), 저크(분홍색) 곡선입니다. 주황색 점선은 각지게 꺾이는 기존 사다리꼴 방식과의 비교선입니다.',
      tip: '속도 곡선 모서리가 각지지 않고 부드러운 S자 모양으로 이어져 기계 볼스크류와 베어링 수명도 크게 늘어납니다.'
    },
    {
      selector: '#rtKernelSummaryCards, #rtKernelStatusBadge',
      key: 'rt-kernel-cards',
      badge: '리눅스 실시간 커널',
      title: '🐧 Ubuntu Server 운영체제 · PREEMPT_RT 커널 · LAN 원격 바인딩 상태',
      desc: '현재 제어기가 돌아가는 운영체제, 실시간 커널(PREEMPT_RT) 적용 여부, 모션 전용 CPU 코어 격리(isolcpus), 외부 PC 접속 주소(FB_HOST), 하드웨어 워치독 생존 신호 횟수를 표시합니다.',
      tip: '모니터 없는 Ubuntu Server 장비에서는 FB_HOST=0.0.0.0으로 실행되어 사내 노트북 웹브라우저로 바로 이 화면에 접속합니다.'
    },
    {
      selector: '#rtWatchdogControls, #btnRtInjectSpike, #btnRtResetStats',
      key: 'rt-watchdog-controls',
      badge: '스캔 지연 감시',
      title: '⏱️ 실시간 스캔 지터 가드밴드(µs) 설정 & 지연 스파이크 결함 시험 (#7001)',
      desc: '제어기가 정해진 주기에서 몇 마이크로초(백만분의 1초, µs)라도 늦어지면 즉시 알람(#7001)을 띄워 모터 오동작을 막는지 모의 시험합니다.',
      tip: '[⚡ 지터 스파이크 결함 주입 (#7001)]을 누르면 허용 한계를 넘는 지연이 발생하며 정비 매뉴얼(SOP-RT-7001)과 알람이 즉시 작동합니다.'
    },
    {
      selector: '#rtJitterStatsStrip, #rtJitterHistogramCanvas',
      key: 'rt-jitter-histogram',
      badge: '마이크로초 정밀도',
      title: '📊 L1 제어 루프 스캔 지터 분포 히스토그램 (0~25µs ~ >500µs)',
      desc: '제어 주기가 얼마나 칼같이 일정한지 6개 구간 막대그래프로 보여줍니다. 왼쪽 초록·하늘색 막대(0~50µs)에 99% 이상 모여 있을수록 최고 등급의 초정밀 제어 상태입니다.',
      tip: 'P99(상위 1% 최악치) 수치가 낮고 일정할수록 고속 EtherCAT 서보 동기화 품질이 완벽하다는 뜻입니다.'
    },
    {
      selector: '#ubuntuDeployCmdBox',
      key: 'ubuntu-deploy-cmd',
      badge: '원클릭 서버 설치',
      title: '🚀 Ubuntu Server 22.04 / 24.04 LTS 현장 설비 자동 설치 명령어',
      desc: '현장 산업용 PC(IPC)에 우분투 서버만 깔려 있으면, 아래 한 줄 명령어로 백그라운드 자동 실행(systemd), 실시간 권한(RTPRIO 95), 방화벽 개방, BangDB 영구 저장소까지 한 번에 세팅됩니다.',
      tip: '도커(Docker) 환경을 선호하는 공장에서는 두 번째 명령어(docker compose up -d --build) 한 줄로 동일하게 기동할 수 있습니다.'
    }
  ];

  function ensureTooltipDom() {
    if (tooltipEl) return tooltipEl;
    tooltipEl = document.createElement('div');
    tooltipEl.className = 'fb-smart-tooltip';
    tooltipEl.setAttribute('role', 'tooltip');
    document.body.appendChild(tooltipEl);
    return tooltipEl;
  }

  // In default 'smart' mode, ONLY explicit buttons, ports, chips, tabs & topbar selectors show tooltips (after 950ms stationary rest).
  // Canvases, FSM nodes, side inspector panels, modal bodies, tables & text inputs never spam popups while working!
  const SMART_ACTION_SELECTOR = [
    'button',
    'a.btn',
    '.tab-btn',
    '.pm-tab-btn',
    '.metric-chip',
    '.hs-chip',
    '.insp-hs-pill',
    '#activeProjectPathChip',
    '.unit-drag-port',
    '.node-port-out-wrap',
    '.inter-unit-wire-group',
    'label.fault-toggle',
    '.tower-lamp',
    '[data-help-title]',
    '#templateSelect',
    '#recipeSelect',
    '#hmiRecipeSelect',
    '#studioRoleSelect'
  ].join(', ');

  function formatModeButtonLabel() {
    if (helpMode === 'off') return '❓ 도움말: OFF';
    if (helpMode === 'full') return '❓ 도움말: 상세';
    return '❓ 도움말: 요약';
  }

  function syncHelpButtonsUI() {
    ['helpToggleBtn', 'hmiHelpToggleBtn'].forEach(id => {
      const b = document.getElementById(id);
      if (!b) return;
      b.textContent = formatModeButtonLabel();
      b.classList.toggle('btn-reset', helpMode === 'full');
      b.classList.toggle('off', helpMode === 'off');
    });
  }

  function injectHelpToggleButton() {
    // Studio topbar
    const studioBar = document.querySelector('.studio-tools');
    if (studioBar && !document.getElementById('helpToggleBtn')) {
      const btn = document.createElement('button');
      btn.id = 'helpToggleBtn';
      btn.type = 'button';
      btn.className = 'btn btn-sm help-toggle-btn';
      btn.addEventListener('click', toggleHelpMode);
      studioBar.appendChild(btn);
    }

    // Touch HMI topbar
    const hmiRight = document.getElementById('hmiRoleBtn')?.parentElement;
    if (hmiRight && !document.getElementById('hmiHelpToggleBtn')) {
      const btn = document.createElement('button');
      btn.id = 'hmiHelpToggleBtn';
      btn.type = 'button';
      btn.className = 'btn help-toggle-btn';
      btn.style.padding = '8px 10px';
      btn.addEventListener('click', toggleHelpMode);
      hmiRight.appendChild(btn);
    }

    syncHelpButtonsUI();
  }

  function toggleHelpMode() {
    // Cycle: smart (default quiet) -> off -> full -> smart
    if (helpMode === 'smart') helpMode = 'off';
    else if (helpMode === 'off') helpMode = 'full';
    else helpMode = 'smart';

    localStorage.setItem(STORAGE_KEY, helpMode);
    localStorage.setItem(LEGACY_KEY, helpMode === 'off' ? 'off' : 'on');
    syncHelpButtonsUI();
    hideTooltip();
  }

  function suppressNativeTitles(el) {
    let cur = el;
    while (cur && cur !== document.body) {
      if (cur.hasAttribute && cur.hasAttribute('title')) {
        const raw = cur.getAttribute('title');
        if (raw) cur.setAttribute('data-fb-title', raw);
        cur.removeAttribute('title');
      }
      cur = cur.parentElement;
    }
  }

  function isFocusedEditableField(target) {
    if (!(target instanceof Element)) return false;
    const field = target.closest('input:not([type="checkbox"]):not([type="radio"]):not([type="button"]), textarea, select');
    return !!(field && document.activeElement === field);
  }

  function resolveDescriptor(target, allowAllSurfaces = false) {
    if (!target || typeof target.closest !== 'function') return null;
    if (isFocusedEditableField(target)) return null;

    if (!allowAllSurfaces && helpMode === 'smart') {
      if (!target.closest(SMART_ACTION_SELECTOR)) {
        return null;
      }
    }

    // 1. Explicit data-help-title attribute if present
    const customEl = target.closest('[data-help-title]');
    if (customEl) {
      return {
        key: `custom:${customEl.dataset.helpTitle}`,
        badge: customEl.dataset.helpBadge || '기능 안내',
        title: customEl.dataset.helpTitle,
        desc: customEl.dataset.helpDesc || '',
        tip: customEl.dataset.helpTip || ''
      };
    }

    // 2. Match curated beginner-friendly HELP_RULES
    for (const rule of HELP_RULES) {
      const matched = target.closest(rule.selector);
      if (matched) {
        if (rule.key === 'wafer-die' && matched.hasAttribute('data-die-r')) {
          const r = matched.getAttribute('data-die-r');
          const c = matched.getAttribute('data-die-c');
          const nativeNote = matched.getAttribute('data-fb-title') || '';
          return {
            key: `die-${r}-${c}`,
            badge: `좌표 (${r}, ${c})`,
            title: `💎 서브스트레이트 다이/셀 (Row ${r}, Col ${c})`,
            desc: nativeNote
              ? `현재 상태: ${nativeNote}. 파랑(▶)=작업중, 초록(OK)=양품, 빨강(NG)=불량, 회색(SKP)=건너뜀입니다.`
              : rule.desc,
            tip: '클릭하면 아래 창에 정밀 오차(ΔX, ΔY)가 표시되며, 대기 중인 다이는 작업 제외(Skip)로 전환됩니다.'
          };
        }
        return rule;
      }
    }

    // 3. Fallback: upgrade stashed HTML title attribute only on explicit controls
    const titled = target.closest('[data-fb-title]');
    if (titled) {
      const t = titled.getAttribute('data-fb-title');
      if (t) {
        return {
          key: `fb-title:${t}`,
          badge: '안내',
          title: t,
          desc: '',
          tip: ''
        };
      }
    }

    return null;
  }

  function positionTooltip(clientX, clientY) {
    if (!tooltipEl) return;
    const pad = 14;
    const vw = window.innerWidth;
    const vh = window.innerHeight;
    const rect = tooltipEl.getBoundingClientRect();
    const w = rect.width || 260;
    const h = rect.height || 80;

    let left = clientX + 16;
    let top = clientY + 20;

    if (left + w + pad > vw) {
      left = Math.max(pad, clientX - w - 14);
    }
    if (top + h + pad > vh) {
      top = Math.max(pad, clientY - h - 14);
    }

    tooltipEl.style.left = `${Math.round(left)}px`;
    tooltipEl.style.top = `${Math.round(top)}px`;
  }

  function renderTooltip(desc, x, y, showFullDetail = false) {
    const el = ensureTooltipDom();
    const compact = !showFullDetail && helpMode !== 'full';
    el.classList.toggle('compact', compact);

    activeKey = desc.key;
    shownAtX = x;
    shownAtY = y;

    el.innerHTML = `
      <div class="fb-tt-header" ${!desc.desc && compact ? 'style="margin-bottom:0;padding-bottom:0;border-bottom:none;"' : ''}>
        <span class="fb-tt-title">${esc(desc.title)}</span>
        ${desc.badge ? `<span class="fb-tt-badge">${esc(desc.badge)}</span>` : ''}
      </div>
      ${desc.desc ? `<div class="fb-tt-desc">${esc(desc.desc)}</div>` : ''}
      ${!compact && desc.tip ? `<div class="fb-tt-tip">💡 <strong>팁:</strong> ${esc(desc.tip)}</div>` : ''}
    `;

    positionTooltip(x, y);
    el.classList.add('visible');
  }

  function hideTooltip() {
    if (showTimer) {
      clearTimeout(showTimer);
      showTimer = null;
    }
    activeKey = '';
    tooltipEl?.classList.remove('visible');
  }

  function onPointerMove(ev) {
    // Never show or keep tooltips during any active drag/press
    if (ev.buttons !== 0) {
      hideTooltip();
      return;
    }

    const stepMove = Math.hypot(ev.clientX - lastX, ev.clientY - lastY);
    lastX = ev.clientX;
    lastY = ev.clientY;

    if (ev.target instanceof Element) {
      suppressNativeTitles(ev.target);
    }

    const isToggleBtn = ev.target instanceof Element && !!ev.target.closest('#helpToggleBtn, #hmiHelpToggleBtn');

    if (helpMode === 'off' && !isToggleBtn) {
      hideTooltip();
      return;
    }

    const allowAll = helpMode === 'full' || ev.altKey;
    const desc = resolveDescriptor(ev.target, allowAll);
    if (!desc) {
      hideTooltip();
      return;
    }

    // If already showing this tooltip: keep it stationary, and dismiss as soon as cursor moves away (> 22px)
    if (activeKey === desc.key && tooltipEl?.classList.contains('visible')) {
      if (Math.hypot(lastX - shownAtX, lastY - shownAtY) > 22) {
        hideTooltip();
      }
      return;
    }

    // If switching away from an active tooltip, hide immediately
    if (activeKey && activeKey !== desc.key) {
      hideTooltip();
    }

    // True stationary dwell: reset timer whenever cursor moves >= 1.5px so sweeping across UI never flashes popups
    if (stepMove >= 1.5 && showTimer) {
      clearTimeout(showTimer);
      showTimer = null;
    }
    if (showTimer) return;

    const dwellMs = helpMode === 'full' ? 700 : 950;
    const wantFull = allowAll;
    showTimer = setTimeout(() => {
      showTimer = null;
      const currentEl = document.elementFromPoint(lastX, lastY);
      if (!currentEl) return;
      suppressNativeTitles(currentEl);
      const confirmed = resolveDescriptor(currentEl, wantFull);
      if (confirmed) {
        renderTooltip(confirmed, lastX, lastY, wantFull);
      }
    }, dwellMs);
  }

  function esc(s) {
    return String(s ?? '')
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;');
  }

  function initSmartTooltips() {
    injectHelpToggleButton();
    ensureTooltipDom();
    document.addEventListener('pointermove', onPointerMove, { passive: true });
    document.addEventListener('pointerdown', hideTooltip, { passive: true });
    document.addEventListener('wheel', hideTooltip, { passive: true });
    document.addEventListener('keydown', hideTooltip, { passive: true });
    window.addEventListener('scroll', hideTooltip, true);
    window.addEventListener('blur', hideTooltip);
  }

  if (document.readyState === 'loading') {
    window.addEventListener('DOMContentLoaded', initSmartTooltips);
  } else {
    initSmartTooltips();
  }
})();
