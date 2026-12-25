// 용어 사전: 자동화 기본 지식(PLC·센서·실린더·서보)만 있는 사용자를 위해
// 이 프로그램의 용어를 현장 용어로 풀어 준다.
// - window.Glossary.open(term?) 로 열고, 화면 어디서든 [data-term="..."] 요소를 클릭하면 해당 용어로 연다.
// - Studio(index.html)와 터치 HMI(hmi.html)가 함께 쓴다.
(() => {
  // plc: PLC/현장에서 같은 개념. tags: 검색 보조어
  const TERMS = [
    { term: '시퀀스 (FSM)', group: '설계', plc: 'SFC · 스텝 래더',
      desc: '설비가 어떤 순서로 움직일지 정한 흐름입니다. 이 프로그램에서는 상자(스텝)와 화살표(전이)로 그립니다. FSM은 "유한 상태 기계"의 약자로, 스텝 시퀀스와 같은 뜻입니다.',
      tags: 'fsm 상태머신 상태 머신 sfc 순서' },
    { term: '스텝 (상태 노드)', group: '설계', plc: 'SFC 스텝 · 스텝 번호',
      desc: '설비가 한 가지 일을 하거나 무언가를 기다리는 한 단계입니다. 예: "Z축 하강", "흡착 확인 대기". 스텝에 들어갈 때 실행할 동작(진입 액션)과 제한시간을 정합니다.',
      tags: 'state node 노드 상태' },
    { term: '전이 (연결선)', group: '설계', plc: '전이 조건 · 스텝 진행 조건',
      desc: '다음 스텝으로 넘어가는 조건입니다. 예: "실린더 전진 센서 ON", "500ms 경과". 조건이 맞으면 화살표 방향으로 넘어갑니다.',
      tags: 'transition edge 전이선 조건' },
    { term: '유닛', group: '설계', plc: '병렬 시퀀스 · 프로그램 블록',
      desc: '따로 움직이는 설비의 한 부분입니다(예: 로더, 본드헤드, 언로더). 유닛마다 자기 시퀀스가 있고 동시에 돌아갑니다.',
      tags: 'unit 병렬' },
    { term: '핸드셰이크', group: '설계', plc: '인터록 비트 주고받기',
      desc: '유닛끼리 "자재 놓았음", "받을 준비 됐음" 같은 신호를 주고받는 약속입니다. 한쪽이 신호를 켜면 다른 쪽 스텝이 그것을 조건으로 진행합니다.',
      tags: 'handshake hs_ 신호 버스' },
    { term: '진입 액션', group: '설계', plc: '스텝의 출력 코일',
      desc: '스텝에 들어가는 순간 실행할 명령입니다. 예: 축을 정해진 포지션으로 이동, 실린더 전진, 진공 ON.',
      tags: 'entry action 명령 command' },
    { term: '제한시간 · 알람코드', group: '설계', plc: '스텝 타임아웃 타이머',
      desc: '스텝이 이 시간 안에 끝나지 않으면 알람을 냅니다. 알람코드는 알람 화면과 기록에 표시되는 번호입니다.',
      tags: 'timeout 타임아웃 alarm code' },
    { term: '멈춤점 (브레이크포인트)', group: '설계', plc: '스텝 정지 디버그',
      desc: '지정한 스텝에 도달하면 시퀀스가 자동으로 멈춥니다. 동작을 하나씩 확인할 때 씁니다.',
      tags: 'breakpoint bp 디버그' },
    { term: '한 스텝씩 실행', group: '설계', plc: '스텝 진행 수동 모드',
      desc: '연속으로 돌지 않고, 버튼을 누를 때마다 한 스텝만 진행합니다. 시운전 때 순서를 확인하는 용도입니다.',
      tags: 'single step 싱글 스텝 디버그' },

    { term: 'PackML (운전 상태)', group: '운전', plc: '자동/수동/정지 운전 모드',
      desc: '설비 운전 상태를 정한 국제 표준(ISA-TR88)입니다. 정지됨 → [원점 초기화] → 운전 준비 완료 → [자동 시작] → 자동 운전 중 순서로 갑니다. 어느 설비든 같은 순서로 다룰 수 있게 해 줍니다.',
      tags: 'packml isa88 isa-88 상태 stopped idle execute held aborted' },
    { term: '원점 초기화 (Reset)', group: '운전', plc: '원점 복귀 · 초기화',
      desc: '모든 축과 실린더를 시작 위치로 보내고 "운전 준비 완료" 상태로 만듭니다. 정지 후 다시 생산하려면 먼저 눌러야 합니다.',
      tags: 'reset 리셋 원점 홈' },
    { term: '일시정지 · 운전 재개 (Hold · Unhold)', group: '운전', plc: '사이클 정지 · 재기동',
      desc: '진행 중인 작업을 잃지 않고 잠시 멈춘 뒤, 멈춘 곳부터 이어서 생산합니다.',
      tags: 'hold unhold held 일시정지 재개' },
    { term: '알람 해제 (Clear)', group: '운전', plc: '알람 리셋',
      desc: '비상정지 뒤 원인을 없앤 다음 알람을 지웁니다. 해제 후에는 [원점 초기화]부터 다시 시작합니다.',
      tags: 'clear 클리어 알람 리셋' },
    { term: '비상정지 (EMO · Abort)', group: '운전', plc: 'EMO · 비상정지 회로',
      desc: '모든 출력을 즉시 끊습니다. 어떤 상태에서도 누를 수 있습니다. 비상정지 스위치나 안전문이 걸려 있으면 "비상정지: 걸림"으로 표시됩니다.',
      tags: 'emo abort estop e-stop 비상 래치' },
    { term: '레시피', group: '운전', plc: '품종 데이터 · 모델 파라미터',
      desc: '제품마다 다른 설정값(대기시간, 허용오차, 목표 수량 등) 묶음입니다. 품종을 바꿀 때 레시피만 바꿉니다.',
      tags: 'recipe rcp 품종 파라미터' },
    { term: 'LOT · 목표 수량', group: '운전', plc: '로트 · 생산 카운터',
      desc: '한 번에 생산하는 묶음입니다. 목표 수량을 채우면 "생산 완료" 상태가 됩니다.',
      tags: 'lot pcs 생산 수량' },
    { term: '터치 HMI', group: '운전', plc: 'HMI · 터치 패널',
      desc: '현장 작업자용 운전 화면입니다. 큰 버튼으로 운전·알람 해제만 할 수 있습니다.',
      tags: 'hmi 터치 패널 오퍼레이터' },

    { term: '티칭 (Teach)', group: '연결', plc: '포지션 티칭',
      desc: '축을 원하는 위치로 옮긴 뒤 [티칭]을 누르면 현재 위치가 그 포지션 값으로 저장됩니다.',
      tags: 'teach teaching 포지션 위치' },
    { term: '포지션', group: '연결', plc: '포지션 테이블',
      desc: '축이 가야 할 위치에 이름을 붙인 것입니다(예: Pos_PickDown). 시퀀스에서는 이 이름으로 이동 명령을 줍니다.',
      tags: 'position pos 위치' },
    { term: 'DI · DO', group: '연결', plc: '입력(X) · 출력(Y)',
      desc: 'DI는 디지털 입력(센서, 스위치), DO는 디지털 출력(솔레노이드 밸브, 램프)입니다.',
      tags: 'di do input output 입력 출력 x y' },
    { term: '강제 출력 (Force)', group: '연결', plc: '강제 ON/OFF',
      desc: '시퀀스와 상관없이 입출력을 강제로 켜거나 끕니다. 배선 확인용이며, 확인 후에는 반드시 [전체 Force 해제]를 누르세요. 비상정지 시 자동 해제됩니다.',
      tags: 'force 강제 오버라이드' },
    { term: '인터락', group: '연결', plc: '인터록 (B접점 조건)',
      desc: '위험한 동작을 막는 조건입니다. 예: "클램프 전진 중에는 Z축 하강 금지". 래더 형태로 보고 편집합니다.',
      tags: 'interlock 인터록 래더 안전' },
    { term: '래더 (LD)', group: '연결', plc: '래더 다이어그램',
      desc: 'PLC 래더와 같은 그림입니다. 이 프로그램에서는 인터락 규칙을 래더로 보여 주고, 접점 상태를 실시간으로 표시합니다.',
      tags: 'ladder ld iec 61131' },
    { term: '실린더 응답시간', group: '연결', plc: '실린더 동작 시간 · 센서 도달 시간',
      desc: '출력을 켠 뒤 끝단 센서가 들어오기까지 걸린 시간입니다. 길어지면 에어 압력이나 실린더 상태를 의심합니다.',
      tags: '응답 시간 실린더 actuator timing' },
    { term: '통신 드라이버', group: '연결', plc: 'PLC 링크 · 필드버스 설정',
      desc: '실제 PLC·서보·CNC와 통신하는 설정입니다(EtherCAT, Modbus 등). 없으면 가상(시뮬레이션)으로 돌아갑니다.',
      tags: 'driver 드라이버 fieldbus ethercat modbus 필드버스' },
    { term: 'SECS/GEM', group: '연결', plc: '상위(MES) 통신 규격',
      desc: '반도체 공장에서 설비와 상위 시스템(MES)이 주고받는 표준 통신입니다. 상위가 레시피를 바꾸거나 시작 명령을 보낼 수 있습니다.',
      tags: 'secs gem hsms mes 상위' },
    { term: '캘리브레이션', group: '연결', plc: '카메라-축 좌표 보정',
      desc: '카메라가 본 위치(픽셀)를 축 좌표(mm)로 바꾸는 값을 맞추는 작업입니다.',
      tags: 'calibration 캘리브 비전 vision' },
    { term: '실장비 모드', group: '연결', plc: '실기 운전 (시뮬레이션 OFF)',
      desc: '가상 설비를 끄고 실제 PLC·리모트 I/O와 입출력을 주고받는 모드입니다. 모든 입출력에 드라이버와 주소가 있어야 저장됩니다. 출력은 OFF로 시작하고, 통신이 끊기면 바로 비상정지합니다. 축은 모션 컨트롤러가 원점 완료를 알려 줘야 움직입니다.',
      tags: 'real plant mode 실기 실장비 시뮬레이션 off' },
    { term: 'I/O 주소 (매핑)', group: '연결', plc: 'I/O 할당표 · 디바이스 주소',
      desc: '프로그램의 입출력 이름을 실제 장비의 주소에 연결한 것입니다. 적는 방법은 PLC마다 다릅니다. 예: Modbus TCP는 DI:0 · COIL:0, MELSEC은 X:0x1F · M:200, 지멘스 S7은 DB10.DBX0.0, LS XGT는 M0010A. [자동 주소 채우기]는 채널 순서대로 주소를 넣으므로 배선표와 꼭 맞춰 보세요.',
      tags: 'address mapping 매핑 주소 modbus coil di' },
    { term: 'PLC 위치결정 축', group: '연결', plc: '위치결정 모듈 · 서보 축 제어',
      desc: 'PLC가 서보를 직접 움직이고, 이 프로그램은 [원점 시작]·[이동 시작] 요청과 목표 위치만 보내는 방식입니다. PLC는 [원점 완료]·[이동 중] 신호와 현재 위치를 돌려줍니다. 실장비에서 [원점 초기화]를 누르면 원점이 없는 축에 원점 요청을 보내고 모두 끝날 때까지 기다립니다.',
      tags: 'positioning homing 원점 위치결정 서보 qd75 xgf' },
    { term: 'I/O 엔진 (HAL)', group: '연결', plc: 'I/O 리프레시 · 프로세스 이미지',
      desc: '프로그램과 입출력 사이에서 신호를 주고받는 부분입니다. "고속(네이티브)"이 기본이고, 없으면 "표준"으로 동작합니다. 보통 신경 쓰지 않아도 됩니다.',
      tags: 'hal 엔진 process image' },

    { term: '가상 시운전 (디지털 트윈)', group: '검증', plc: '시뮬레이션 디버그',
      desc: '실제 장비 없이 가상 설비(센서·실린더·축 응답을 흉내 내는 모델)로 시퀀스를 돌려 보는 것입니다. 장비 입고 전에 순서·인터락을 확인할 수 있습니다.',
      tags: 'digital twin 트윈 시뮬레이션 가상' },
    { term: '출하 전 점검 (FAT)', group: '검증', plc: '출하 검사',
      desc: 'Factory Acceptance Test. 비상정지, 인터락, 알람 복구, LOT 완료 같은 항목을 자동으로 시험하고 성적서를 만듭니다.',
      tags: 'fat 출하 검증 성적서' },
    { term: '결함 주입', group: '검증', plc: '고장 모의 시험',
      desc: '일부러 고장(안전문 열림, 센서 끼임 등)을 만들어 알람과 복구가 제대로 되는지 시험합니다. 시험 후 반드시 끄세요.',
      tags: 'fault injection 결함 고장' },
    { term: '신호 파형', group: '검증', plc: '트렌드 · 타이밍 차트',
      desc: '센서·출력·축 위치가 시간에 따라 어떻게 바뀌는지 그래프로 봅니다. 어느 동작이 느린지 찾을 때 씁니다.',
      tags: 'oscilloscope 오실로스코프 scope 파형 트렌드' },
    { term: '코드 생성', group: '검증', plc: '프로그램 변환 · 컴파일',
      desc: '그린 시퀀스를 검사한 뒤 실행용 코드로 바꿉니다. 생성된 코드는 직접 고칠 필요가 없습니다.',
      tags: 'codegen code partial class c# 코드' },
    { term: '버전 기록', group: '검증', plc: '프로그램 백업 · 비교',
      desc: '저장할 때마다 프로젝트 전체가 번호를 달고 자동으로 남습니다. 무엇이 바뀌었는지 보고, 이름을 붙이고, 예전 버전으로 되돌릴 수 있습니다. 되돌려도 지금 버전은 지워지지 않습니다.',
      tags: 'version 버전 이력 비교 복원 되돌리기 스냅샷 diff' },

    { term: 'OEE (설비 종합 효율)', group: '분석', plc: '가동률',
      desc: '가동률 × 성능 × 양품률. 설비가 실제로 얼마나 잘 쓰이고 있는지 한 숫자로 보여 줍니다.',
      tags: 'oee 가동률 효율' },
    { term: 'SPC (품질 관리도)', group: '분석', plc: '관리도',
      desc: '측정값이 정상 범위 안에서 움직이는지 그래프로 감시합니다. 벗어나기 전에 경향을 보고 조치합니다.',
      tags: 'spc 관리도 cpk 품질' },
    { term: '예지보전', group: '분석', plc: '부품 수명 · 교체 주기 관리',
      desc: '동작 횟수와 응답시간 변화로 부품이 언제쯤 고장 날지 미리 알려 줍니다.',
      tags: 'predictive maintenance 예지 보전 수명' },
    { term: '제어 주기 (스캔 타임)', group: '분석', plc: 'PLC 스캔 타임',
      desc: '시퀀스가 한 바퀴 도는 주기입니다(기본 10ms). 주기가 흔들리는 정도를 지터라고 합니다.',
      tags: 'scan cycle 지터 jitter rt 실시간 주기' },
    { term: '권한 (Operator · Engineer · Admin)', group: '분석', plc: '로그인 레벨',
      desc: 'Operator는 운전만, Engineer는 설계·티칭까지, Admin은 모든 설정을 바꿀 수 있습니다.',
      tags: 'rbac role 권한 operator engineer admin' }
  ];

  let drawer, listEl, searchEl;

  const esc = s => String(s).replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const norm = s => String(s).toLowerCase().replace(/\s+/g, '');

  function matches(t, q) {
    if (!q) return true;
    return norm(`${t.term} ${t.plc} ${t.tags} ${t.desc}`).includes(norm(q));
  }

  function render(q = '', focusTerm = null) {
    const groups = {};
    TERMS.filter(t => matches(t, q)).forEach(t => (groups[t.group] ||= []).push(t));
    const names = Object.keys(groups);
    listEl.innerHTML = names.length
      ? names.map(g => `
        <section class="gl-group">
          <h3>${esc(g)}</h3>
          ${groups[g].map(t => `
            <article class="gl-item" data-gl="${esc(t.term)}">
              <div class="gl-term">${esc(t.term)}</div>
              <div class="gl-plc">PLC에서는 <strong>${esc(t.plc)}</strong></div>
              <p>${esc(t.desc)}</p>
            </article>`).join('')}
        </section>`).join('')
      : '<p class="gl-empty">찾는 용어가 없습니다. 다른 말로 검색해 보세요.</p>';
    if (focusTerm) {
      const el = [...listEl.querySelectorAll('.gl-item')].find(e => e.dataset.gl === focusTerm);
      if (el) { el.classList.add('gl-focus'); el.scrollIntoView({ block: 'center' }); }
    }
  }

  function build() {
    drawer = document.createElement('aside');
    drawer.className = 'glossary-drawer hidden';
    drawer.setAttribute('aria-label', '용어 사전');
    drawer.innerHTML = `
      <div class="gl-head">
        <strong>📖 용어 사전</strong>
        <span class="gl-sub">이 프로그램의 말 ↔ 현장(PLC) 말</span>
        <button class="btn btn-sm gl-close" title="닫기 (Esc)">✕</button>
      </div>
      <input class="gl-search" type="search" placeholder="예: 스텝, 인터락, reset, 티칭" aria-label="용어 검색" />
      <div class="gl-list"></div>`;
    document.body.appendChild(drawer);
    listEl = drawer.querySelector('.gl-list');
    searchEl = drawer.querySelector('.gl-search');
    searchEl.addEventListener('input', () => render(searchEl.value));
    drawer.querySelector('.gl-close').addEventListener('click', close);
    document.addEventListener('keydown', e => { if (e.key === 'Escape' && !drawer.classList.contains('hidden')) close(); });
  }

  // 화면 어디서든 data-term 요소를 누르면 해당 용어 설명을 연다 (사전을 아직 안 만들었어도 동작)
  document.addEventListener('click', e => {
    const el = e.target.closest?.('[data-term]');
    if (el && !el.closest('.glossary-drawer')) { e.preventDefault(); open(el.dataset.term); }
  });

  function open(term = null) {
    if (!drawer) build();
    drawer.classList.remove('hidden');
    const t = term && TERMS.find(x => x.term === term || norm(x.term).includes(norm(term)) || norm(x.tags).includes(norm(term)));
    searchEl.value = '';
    render('', t?.term || null);
    if (!t) searchEl.focus();
  }

  function close() { drawer?.classList.add('hidden'); }

  function toggle() {
    if (drawer && !drawer.classList.contains('hidden')) close(); else open();
  }

  window.Glossary = { open, close, toggle, terms: TERMS };
})();
