// 四种点胶阀模拟端到端验证 (Node 24, 全局 WebSocket)
// 用法: node tests-valve-sim.js [port]
const PORT = process.argv[2] || '8540';
const WS = `ws://127.0.0.1:${PORT}/ws`;

let passed = 0, failed = 0;
const ok = (cond, name, detail = '') => {
  if (cond) { passed++; console.log(`  PASS  ${name}${detail ? ' — ' + detail : ''}`); }
  else { failed++; console.log(`  FAIL  ${name}${detail ? ' — ' + detail : ''}`); }
};
const sleep = (ms) => new Promise(r => setTimeout(r, ms));

const ws = new WebSocket(WS);
let latest = null;
const events = [];
let openResolve;
const opened = new Promise(r => { openResolve = r; });

ws.onopen = () => openResolve();
ws.onmessage = (e) => {
  const msg = JSON.parse(e.data);
  if (msg.type === 'state') latest = msg;
  if (msg.type === 'event') events.push(msg);
};
ws.onerror = (e) => { console.error('WS error', e.message || e); process.exit(2); };

const send = (obj) => ws.send(JSON.stringify(obj));
const waitState = async (pred, timeoutMs = 3000) => {
  const t0 = Date.now();
  while (Date.now() - t0 < timeoutMs) {
    if (latest && pred(latest)) return latest;
    await sleep(25);
  }
  return null;
};
const waitEvents = async (substr, timeoutMs = 3000) => {
  const t0 = Date.now();
  while (Date.now() - t0 < timeoutMs) {
    const hit = events.find(m => (m.msg || '').includes(substr));
    if (hit) return hit;
    await sleep(25);
  }
  return null;
};

(async () => {
  await opened;
  await waitState(s => s.valveInfo, 3000);
  console.log('== 1. 初始状态与阀目录 ==');
  ok(!!latest, '收到状态包');
  ok(latest.valveInfo?.kind === 'syringe', '默认胶阀为针筒阀', latest.valveInfo?.kind);
  ok(Array.isArray(latest.valveCatalog) && latest.valveCatalog.length === 4, '阀目录包含 4 种', `${latest.valveCatalog?.length}`);

  console.log('== 2. 针筒阀: 气压→流量 + 关胶拉丝拖尾 ==');
  send({ type: 'valve', on: true });
  let st = await waitState(s =>
    s.valveInfo?.effectiveOpen && Math.abs(s.valveInfo?.flowActualMm3PerSec - 20) < 3, 2000);
  ok(!!st, '开阀后出胶并爬升到稳态 (τ=60ms)');
  ok(!!st && Math.abs(st.valveInfo.flowActualMm3PerSec - 20) < 3, '100kPa/25℃ 稳态流量≈20mm³/s', `实际 ${st?.valveInfo?.flowActualMm3PerSec}`);
  send({ type: 'valve', on: false });
  let tailSeen = null;
  for (let i = 0; i < 12; i++) {   // 拖尾 τ≈125ms, 200ms 内应能采到
    await sleep(20);
    if (latest?.valveInfo?.extra?.tailFlowMm3PerSec > 0.05) { tailSeen = latest.valveInfo.extra; break; }
  }
  ok(!!tailSeen, '针筒阀关胶后存在拉丝拖尾', tailSeen ? `拖尾 ${tailSeen.tailFlowMm3PerSec}mm³/s` : '未捕获');
  await sleep(400);

  console.log('== 3. 喷射阀: 温控门限 + 频率打点 ==');
  send({ type: 'valve_select', kind: 'jet' });
  st = await waitState(s => s.valveInfo?.kind === 'jet', 1500);
  ok(!!st, '切换到喷射阀');
  ok(st?.valveInfo?.isContact === false && st?.valveInfo?.standoffMm === 4, '喷射阀非接触, 高度4mm');
  events.length = 0;
  send({ type: 'valve_params', temperatureC: 20, frequencyHz: 100 });   // 低于 30℃ 下限
  await sleep(150);
  const shotsBefore = latest?.valveInfo?.extra?.shotCount ?? 0;
  send({ type: 'valve', on: true });
  await sleep(500);
  const gated = latest?.valveInfo;
  ok(gated?.effectiveOpen === false && (gated?.extra?.shotCount ?? 0) === shotsBefore, '低温禁止喷射 (门限生效)', `tempOk=${gated?.extra?.tempOk}`);
  const gateEvent = await waitEvents('未达喷射下限', 1500);
  ok(!!gateEvent, '收到温控门限告警事件');
  send({ type: 'valve', on: false });

  send({ type: 'valve_params', temperatureC: 45, frequencyHz: 120 });
  await sleep(150);
  send({ type: 'valve', on: true });
  st = await waitState(s => (s.valveInfo?.extra?.shotCount ?? 0) > 0, 1500);
  ok(!!st, '升温后喷射计数增加', `shotCount=${st?.valveInfo?.extra?.shotCount}`);
  ok((st?.valveInfo?.flowActualMm3PerSec ?? 0) > 10, '喷射等效流量 = 频率×单点胶量', `flow=${st?.valveInfo?.flowActualMm3PerSec}`);
  send({ type: 'valve', on: false });

  console.log('== 4. 螺杆阀: 转速线性出胶 ==');
  send({ type: 'valve_select', kind: 'screw' });
  await waitState(s => s.valveInfo?.kind === 'screw', 1500);
  send({ type: 'valve_params', pressureKpa: 300 });   // 螺杆语义: 转速 rpm
  await sleep(150);
  send({ type: 'valve', on: true });
  st = await waitState(s => (s.valveInfo?.extra?.rpmActual ?? 0) > 285, 3000);
  ok(!!st, '电机转速爬升 (τ=150ms)', `rpm=${st?.valveInfo?.extra?.rpmActual}`);
  const rpm = st?.valveInfo?.extra?.rpmActual ?? 0;
  ok(Math.abs((st?.valveInfo?.flowActualMm3PerSec ?? 0) - 0.05 * rpm) < 1.5,
    '流量与转速严格线性 (0.05mm³/rpm)', `flow=${st?.valveInfo?.flowActualMm3PerSec} @ ${rpm}rpm`);
  send({ type: 'valve', on: false });

  console.log('== 5. 撞针回吸阀: 满回吸断胶干净 ==');
  send({ type: 'valve_select', kind: 'pneumatic' });
  await waitState(s => s.valveInfo?.kind === 'pneumatic', 1500);
  send({ type: 'valve_params', pressureKpa: 100, vacuumKpa: -20 });
  await sleep(150);
  send({ type: 'valve', on: true });
  st = await waitState(s => s.valveInfo?.effectiveOpen, 1500);
  ok(Math.abs((st?.valveInfo?.flowActualMm3PerSec ?? 0) - 25) < 3, '撞针阀流量≈25mm³/s', `flow=${st?.valveInfo?.flowActualMm3PerSec}`);
  send({ type: 'valve', on: false });
  await sleep(120);
  ok((latest?.valveInfo?.extra?.cleanCutoff ?? false) === true, '满回吸 (-20kPa) 断胶干净');
  ok((latest?.valveInfo?.extra?.tailFlowMm3PerSec ?? 0) < 0.05, '无拖尾残留', `tail=${latest?.valveInfo?.extra?.tailFlowMm3PerSec}`);

  console.log('== 6. glue_flow 手动覆盖 ==');
  send({ type: 'valve_select', kind: 'syringe' });
  await waitState(s => s.valveInfo?.kind === 'syringe', 1500);
  send({ type: 'glue_flow', mm3PerSec: 30 });
  send({ type: 'valve', on: true });
  st = await waitState(s => s.valveInfo?.effectiveOpen, 1500);
  ok(Math.abs((st?.valveInfo?.flowActualMm3PerSec ?? 0) - 30) < 0.5, '覆盖流量=30', `flow=${st?.valveInfo?.flowActualMm3PerSec}`);
  send({ type: 'glue_flow', mm3PerSec: 0 });
  await sleep(300);
  ok(Math.abs((latest?.valveInfo?.flowActualMm3PerSec ?? 0) - 20) < 3, '取消覆盖回到阀物理 (≈20)', `flow=${latest?.valveInfo?.flowActualMm3PerSec}`);
  send({ type: 'valve', on: false });

  console.log('== 7. 喷射阀作业 Z 抬高 (非接触 4mm) ==');
  send({ type: 'valve_select', kind: 'jet' });
  await waitState(s => s.valveInfo?.kind === 'jet', 1500);
  send({ type: 'upload', name: 'verify-jet', steps: [
    { kind: 'dispense', points: [[-50, -50, 2], [50, 50, 2]], feed: 60, valveOn: true },
  ] });
  await sleep(200);
  send({ type: 'run' });
  st = await waitState(s => (s.mode || '').includes('Dispensing'), 5000);
  ok(!!st, '作业进入点胶相');
  let zOk = false, zSample = null;
  for (let i = 0; i < 20; i++) {
    await sleep(40);
    if (latest && (latest.mode || '').includes('Dispensing')) {
      zSample = latest.z?.pos;
      if (Math.abs(zSample - 6) < 0.6) { zOk = true; break; }
    }
  }
  ok(zOk, '喷射时点胶高度 = 编程Z(2) + 4mm', `z=${zSample}`);
  send({ type: 'estop' });
  await sleep(200);
  send({ type: 'reset_alarm' });

  console.log(`\n结果: ${passed} 通过, ${failed} 失败`);
  ws.close();
  process.exit(failed > 0 ? 1 : 0);
})().catch(e => { console.error(e); process.exit(2); });
