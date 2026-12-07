import {
  initScene, updatePositions, setPreviewPath, clearTrail,
  loadStlModel, clearModel, buildMachine, getMachineConfig,
  setSensorSignals, setVisibility, resetView, focusWorkspace,
  setProductionConfig, loadProductionModel, updateProduction, updateWorld,
  setValveType, setValveInfo, setSampleTarget,
  DEFAULT_MACHINE,
} from './scene.js';
import * as sceneApi from './scene.js';   // 开发期运动学自检入口
import { connect, send, isConnected, deviceInfo } from './link.js';

// 设备页横幅: 显示当前设备名与连接端口 (设备管理器跳转过来时带 ?name=&port=)
{
  const info = deviceInfo();
  document.title = info.name ? `${info.name} · 3D 点胶控制` : '3D 点胶控制系统';
  const h2 = document.querySelector('#panel .section h2');
  if (h2) h2.textContent = info.name ? `${info.name}` : '3D 点胶控制';
  const badge = document.getElementById('status-badge');
  if (badge) badge.title = `连接目标 ws://localhost:${info.port}/ws (服务未启动时无法连接)`;
}

// 开发模式下暴露场景 API 供自检 (生产构建中 import.meta.env.DEV=false, 会被 tree-shake 移除)
if (import.meta.env.DEV) window.__dispenseScene = sceneApi;

// ---------------------------------------------------------------------------
// UI 绑定 + 主循环
// ---------------------------------------------------------------------------

const container = document.getElementById('canvas-container');
initScene(container);

// 状态缓存 (用于平滑插值)
let targetState = { x: 0, y: 0, z: 0, a: 0, c: 0, toolLen: 60, valve: false, collision: false };
let displayState = { x: 0, y: 0, z: 0, a: 0, c: 0, toolLen: 60, valve: false };
let latestGlue = null;   // 胶水模拟状态 (胶宽/溢胶), 驱动胶道粗细与颜色
let productionSnapshot = { phase: 'Idle', progress: 0, completedCount: 0, batchCount: 0 };
let productionConfigMsg = null;
let modelSync = { status: 'waiting' };
let lastWorld = null;             // 最近一次设备世界快照 (推断模式判别用)
let inferredModeActive = false;   // renderProduction 仲裁结果 (推断模式下禁发生产指令)
let placeholderNoted = false;     // 示意工件提示只发一次

const $ = (id) => document.getElementById(id);

// 连接服务端
connect(
  (state) => {
    targetState = {
      x: state.x?.pos ?? 0,
      y: state.y?.pos ?? 0,
      z: state.z?.pos ?? 0,
      a: state.a?.pos ?? 0,
      c: state.c?.pos ?? 0,
      toolLen: state.rtcp?.toolLength ?? 60,
      valve: state.valve ?? false,
      collision: state.collision ?? false,
    };
    setSampleTarget(targetState);   // 胶路采样用目标 TCP (不受渲染平滑滞后)
    $('x-pos').textContent = targetState.x.toFixed(3);
    $('y-pos').textContent = targetState.y.toFixed(3);
    $('z-pos').textContent = targetState.z.toFixed(3);

    // 更新轴状态和传感器 LED, 同时驱动 3D 传感器标记
    const signals = {};
    ['x', 'y', 'z'].forEach(ax => {
      const axData = state[ax];
      if (!axData) return;
      const stateEl = $(`${ax}-state`);
      if (stateEl) {
        stateEl.textContent = axData.state || 'Idle';
        stateEl.className = 'axis-state ' + (axData.state || 'Idle').toLowerCase();
      }
      const sen = axData.sensors;
      if (sen) {
        const homeEl = $(`${ax}-home`);
        const limPosEl = $(`${ax}-limpos`);
        const limNegEl = $(`${ax}-limneg`);
        if (homeEl) homeEl.classList.toggle('active', !!sen.home);
        if (limPosEl) limPosEl.classList.toggle('active', !!sen.limPos);
        if (limNegEl) limNegEl.classList.toggle('active', !!sen.limNeg);
        signals[ax] = { home: !!sen.home, limPos: !!sen.limPos, limNeg: !!sen.limNeg };
      }
    });
    setSensorSignals(signals);

    const valveBtn = $('btn-valve');
    valveBtn.className = 'toggle ' + (targetState.valve ? 'on' : 'off');
    valveBtn.textContent = '胶阀: ' + (targetState.valve ? '开' : '关');

    // 胶水模拟面板 + 工件世界状态 (上位机驱动生产时工件由设备世界模拟带动)
    latestGlue = state.glue || null;
    lastWorld = state.world || lastWorld;
    if (state.world) updateWorld(state.world);
    renderGluePanel(state.glue, state.world);
    // 上位机驱动模式提示 (延迟确认, 避免 P9 连接初期 config 尚未重放时误报)
    if (state.world && !placeholderNoted) {
      placeholderNoted = true;
      setTimeout(() => {
        if (!productionConfigMsg && lastWorld) {
          logEvent({ level: 'info', msg: '上位机驱动模式：3D 夹具/工件来自设备世界快照（示意工件）' });
        }
      }, 2000);
    }

    // 胶阀: 3D 模型切换 + 面板 (类型/参数/动态状态)
    if (state.valveInfo) {
      setValveType(state.valveInfo.kind);
      setValveInfo(state.valveInfo);
      renderValvePanel(state.valveInfo);
    }

    if (targetState.collision) showAlert(state.collisionMsg || '检测到撞机风险');

    inferProduction(state);
  },
  (pathMsg) => { setPreviewPath(pathMsg.points3d); },
  (event) => { logEvent(event); },
  (isConn) => {
    const badge = $('status-badge');
    if (isConn) {
      badge.className = 'badge connected';
      badge.textContent = '已连接';
    } else {
      badge.className = 'badge disconnected';
      badge.textContent = '连接中...';
    }
    renderProduction();
  },
  (configMsg) => { applyServerConfig(configMsg); },
  {
    onProductionConfig(msg) {
      productionConfigMsg = msg;
      setProductionConfig(msg);
      renderProduction();
      logEvent({ level: 'ok', msg: `已同步生产工程 ${msg.projectId || '(未命名)'} 修订 ${msg.revision ?? '—'}` });
    },
    onProduction(snapshot) {
      productionSnapshot = { phase: 'Idle', ...snapshot };
      updateProduction(productionSnapshot);
      renderProduction();
    },
    onModelProgress(info) {
      modelSync = info;
      renderProduction();
    },
    onModelReady(model) {
      try {
        const result = loadProductionModel(model.data, model);
        modelSync = { ...model, status: 'ready' };
        logEvent({ level: 'ok', msg: `生产模型 ${model.fileName} 已加载 (${result.triangles} 个三角面)` });
      } catch (e) {
        modelSync = { ...model, status: 'error', message: `生产模型解析失败：${e.message}` };
        logEvent({ level: 'error', msg: modelSync.message });
      }
      renderProduction();
    },
    onModelError(info) {
      modelSync = info;
      renderProduction();
      logEvent({ level: 'error', msg: info.message || '模型同步失败' });
    },
  }
);

// ---------------------------------------------------------------------------
// P9 生产状态与控制（工艺只读，状态完全来自服务端）
// ---------------------------------------------------------------------------
const PHASE_NAMES = {
  Idle: '空闲', WaitingLoad: '待上料', Loading: '上料中',
  WaitingClamp: '待夹紧', Ready: '待加工', Dispensing: '点胶中',
  WaitingUnload: '待下料', Unloading: '下料中', Completed: '已完成',
  Paused: '已暂停', Blocked: '已阻断',
};
const START_PHASES = ['Idle', 'Ready'];
const STEP_PHASES = ['Idle', 'WaitingLoad', 'WaitingClamp', 'Ready', 'WaitingUnload'];
const RUNNING_PHASES = [
  'WaitingLoad', 'Loading', 'WaitingClamp', 'Ready',
  'Dispensing', 'WaitingUnload', 'Unloading',
];

function snapshotError(error) {
  if (!error) return '';
  if (typeof error === 'string') return error;
  return error.message || error.msg || JSON.stringify(error);
}

// ---------------------------------------------------------------------------
// P10 GantryHost 前端推断: 上位机不发 production_* 指令时, 从 world/io/valveInfo
// 电平与边沿推断生产阶段。仅驱动面板显示, 不回灌 scene.js 工件仲裁。
// ---------------------------------------------------------------------------
const infer = {
  phase: 'Idle', progress: 0, phaseTs: 0,
  pieceIndex: 0, completedCount: 0, runId: null,
  loadStartTs: 0, completedTs: 0,
  dispensedThisPiece: false, openStartTs: 0,
  partPresent: false, clamped: false, paused: false,
  pieceCycleTs: 0, taktHistory: [],          // 整件节拍: 相邻到位沿间隔 (最近10件)
  dispenseHistory: [], lastDispenseMs: null, // 点胶时长: 首开阀沿→末次关阀沿 (最近10件)
  lastCloseTs: 0,                            // 最近一次关阀沿 (图案间关阀只记录, 不结束相位)
  prev: { part: false, clampOk: false, effOpen: false, unloading: false },
};

function inferSetPhase(phase, now) {
  if (infer.phase !== phase) { infer.phase = phase; infer.phaseTs = now; }
}

// 点胶时长结算: GantryHost 夹紧为脉冲命令 (clamp_cmd 到位即释放), 松夹沿不可用作结束信号;
// 改用 首次开阀沿 → 末次关阀沿, 在下料/完成时结算 (多图案间关阀只更新 lastCloseTs)
function inferFinishDispense(now) {
  if (infer.phase === 'Dispensing' && infer.openStartTs > 0) {
    infer.lastDispenseMs = (infer.lastCloseTs > 0 ? infer.lastCloseTs : now) - infer.openStartTs;
    infer.dispenseHistory.push(infer.lastDispenseMs);
    if (infer.dispenseHistory.length > 10) infer.dispenseHistory.shift();
  }
}

function inferProduction(state) {
  if (!state.world || !state.io) return;
  const w = state.world, io = state.io;
  const now = Date.now();
  const part = !!w.partPresent;
  const clampOk = !!w.clampOk;
  const effOpen = !!(state.valveInfo?.effectiveOpen ?? state.valve);
  const p = infer.prev;

  infer.partPresent = part;
  infer.clamped = clampOk;
  infer.paused = !!(state.motion?.paused || state.motion?.softPaused);

  // 整件节拍统计: 相邻 partPresent 上升沿间隔
  if (part && !p.part) {
    if (infer.pieceCycleTs > 0) {
      infer.taktHistory.push(now - infer.pieceCycleTs);
      if (infer.taktHistory.length > 10) infer.taktHistory.shift();
    }
    infer.pieceCycleTs = now;
  }

  const unloadingRise = !!w.unloading && !p.unloading;
  const loading = !!w.loading || (!!io.loaderPick && !part);

  // 转移规则 (边沿检测, 按优先级)
  if (unloadingRise || (!!io.loaderUnload && part)) {
    inferFinishDispense(now);
    inferSetPhase('Unloading', now);
  } else if (p.part && !part) {
    inferFinishDispense(now);
    inferSetPhase('Completed', now);
    infer.completedCount++;
    infer.completedTs = now;
    infer.dispensedThisPiece = false;
  } else if (loading) {
    if (infer.phase === 'Idle' || infer.phase === 'Completed') {
      infer.pieceIndex = infer.completedCount + 1;
      infer.loadStartTs = now;
      infer.runId = 'infer-' + now;
    }
    inferSetPhase('Loading', now);
  } else if (infer.phase === 'Loading' && part && !p.part) {
    inferSetPhase('WaitingClamp', now);
  } else if (infer.phase === 'WaitingClamp' && clampOk && !p.clampOk) {
    inferSetPhase('Ready', now);
  } else if ((infer.phase === 'Ready' || infer.phase === 'Dispensing') &&
             effOpen && !p.effOpen && !infer.dispensedThisPiece) {
    infer.dispensedThisPiece = true;
    infer.openStartTs = now;
    infer.lastCloseTs = 0;
    inferSetPhase('Dispensing', now);
  } else if (infer.phase === 'Dispensing' && p.effOpen && !effOpen) {
    infer.lastCloseTs = now;   // 关阀沿 (可能只是图案间关阀, 不结束相位)
  } else if (infer.phase === 'Completed' && now - infer.completedTs >= 1500) {
    inferSetPhase('Idle', now);
  }

  // 进度为相位估算 (UI 注明"估算")
  const elapsed = (now - infer.phaseTs) / 1000;
  switch (infer.phase) {
    case 'Loading': infer.progress = Math.min(15, 5 + elapsed * 5); break;
    case 'WaitingClamp': infer.progress = Math.min(22, 15 + elapsed * 3.5); break;
    case 'Ready': infer.progress = 25; break;
    case 'Dispensing': {
      const openSec = (now - infer.openStartTs) / 1000;
      const avgMs = infer.dispenseHistory.length ?
        infer.dispenseHistory.reduce((a, b) => a + b, 0) / infer.dispenseHistory.length : 0;
      infer.progress = avgMs > 0 ?
        Math.min(80, 25 + 55 * (openSec * 1000 / avgMs)) : Math.min(75, 25 + openSec * 3);
      break;
    }
    case 'Unloading': infer.progress = Math.min(98, 85 + elapsed * 6.5); break;
    case 'Completed': infer.progress = 100; break;
    default: infer.progress = 0;
  }

  infer.prev = { part, clampOk, effOpen, unloading: !!w.unloading };
  renderProduction();
}

function setProductionEnabled(id, enabled) {
  $(id).disabled = !isConnected() || !enabled;
}

function renderProduction() {
  const config = productionConfigMsg?.config || {};
  // 仲裁: 无生产工程配置且收到过设备世界 → 推断模式;
  // 双保险: 权威快照 runId 存在或相位活跃时弃用推断
  const authoritativeActive = !!productionSnapshot?.runId ||
    !['Idle', 'Completed'].includes(productionSnapshot?.phase || 'Idle');
  const inferredMode = !productionConfigMsg && !!lastWorld && !authoritativeActive;
  inferredModeActive = inferredMode;
  const snapshot = inferredMode ? infer : (productionSnapshot || { phase: 'Idle' });
  const phase = snapshot.phase || 'Idle';

  $('production-project').textContent =
    inferredMode ? '上位机驱动（推断）' : (productionConfigMsg?.projectId || '—');
  $('production-revision').textContent = productionConfigMsg?.revision ?? '—';
  const modelEl = $('model-sync-status');
  const modelState = modelSync.status || 'waiting';
  modelEl.className = `model-status ${modelState}`;
  if (modelState === 'receiving') {
    const percent = modelSync.totalBytes ?
      Math.floor((modelSync.receivedBytes / modelSync.totalBytes) * 100) : 0;
    modelEl.textContent = `模型：${modelSync.fileName || modelSync.modelId || '接收中'} · ` +
      `${modelSync.receivedChunks || 0}/${modelSync.totalChunks || 0} 分片 (${percent}%)`;
  } else if (modelState === 'ready') {
    modelEl.textContent = `模型：${modelSync.fileName || modelSync.modelId || '已同步'} · 已同步`;
  } else if (modelState === 'error') {
    modelEl.textContent = modelSync.message || '模型同步失败';
  } else {
    modelEl.textContent = '模型：等待服务端同步 / 重放';
  }

  const phaseEl = $('production-phase');
  phaseEl.textContent = `${PHASE_NAMES[phase] || phase} · ${phase}`;
  phaseEl.className = 'production-phase' +
    (phase === 'Blocked' ? ' blocked' : (phase === 'Paused' || snapshot.paused ? ' paused' : ''));
  const rawProgress = Number(snapshot.progress);
  const progress = Number.isFinite(rawProgress) ?
    Math.max(0, Math.min(100, rawProgress <= 1 ? rawProgress * 100 : rawProgress)) : 0;
  $('production-progress').value = progress;
  $('production-progress-text').textContent =
    `${Math.round(progress)}%` + (inferredMode && phase !== 'Idle' ? '（估算）' : '');
  $('production-piece').textContent = Number(snapshot.pieceIndex) > 0 ? snapshot.pieceIndex : '—';
  $('production-count').textContent = inferredMode ?
    `${snapshot.completedCount ?? 0} / —` :
    `${snapshot.completedCount ?? 0} / ${snapshot.batchCount ?? config.loading?.batchCount ?? 0}`;
  $('production-part').textContent = snapshot.partPresent ? '已到位' : '未到位';
  $('production-clamp').textContent = snapshot.clamped ? '已夹紧' : '未夹紧';
  $('production-run-id').textContent = snapshot.runId || '—';

  const error = snapshotError(snapshot.error);
  const errorEl = $('production-error');
  if (error || phase === 'Blocked') {
    errorEl.textContent = `阻断原因：${error || '服务端未提供详细原因'}`;
    errorEl.classList.remove('hidden');
  } else {
    errorEl.textContent = '';
    errorEl.classList.add('hidden');
  }

  const modelReady = modelSync.status === 'ready' && !!productionConfigMsg &&
    modelSync.modelId === productionConfigMsg.modelId;
  const paused = phase === 'Paused' || snapshot.paused === true;
  setProductionEnabled('btn-production-start', modelReady && START_PHASES.includes(phase));
  setProductionEnabled('btn-production-step', modelReady && STEP_PHASES.includes(phase));
  setProductionEnabled('btn-production-pause', paused || RUNNING_PHASES.includes(phase));
  $('btn-production-pause').textContent = paused ? '继续' : '暂停';
  setProductionEnabled('btn-production-stop', RUNNING_PHASES.includes(phase) || paused);
  setProductionEnabled('btn-production-retry',
    snapshot.canRetry === true || (phase === 'Blocked' && snapshot.canRetry !== false));
  const resettable = ['Completed', 'Blocked', 'Paused'].includes(phase) ||
    (phase === 'Idle' && !!(snapshot.runId || snapshot.partPresent || snapshot.completedCount || error));
  setProductionEnabled('btn-production-reset', resettable);
  setProductionEnabled('btn-production-part',
    phase === 'WaitingLoad' && !snapshot.partPresent && config.fixture?.autoPartConfirm !== true);
  setProductionEnabled('btn-production-clamp',
    phase === 'WaitingClamp' && !snapshot.clamped && config.fixture?.autoClampConfirm !== true);

  const noteEl = $('production-note');
  if (noteEl) {
    noteEl.textContent = inferredMode ?
      '生产由上位机驱动，状态为前端推断（进度为估算），控制按钮不可用。节拍为本页会话统计。' :
      '工艺由上位机配置；此处仅查看同步场景并操作仿真。';
  }
  // 推断模式专属节拍统计行 (P9 权威模式隐藏)
  const taktEl = $('takt-stats');
  if (taktEl) {
    taktEl.classList.toggle('hidden', !inferredMode);
    if (inferredMode) {
      const fmt = (ms) => ms > 0 ? (ms / 1000).toFixed(1) + 's' : '—';
      const lastTakt = infer.taktHistory.length ? infer.taktHistory[infer.taktHistory.length - 1] : 0;
      const avg = infer.taktHistory.length ?
        infer.taktHistory.reduce((a, b) => a + b, 0) / infer.taktHistory.length : 0;
      $('takt-last').textContent = fmt(lastTakt);
      $('takt-avg').textContent = fmt(avg);
      $('takt-dispense').textContent = fmt(infer.lastDispenseMs ?? 0);
      const running = !['Idle', 'Completed'].includes(infer.phase) && infer.loadStartTs > 0;
      $('takt-current').textContent = running ? fmt(Date.now() - infer.loadStartTs) : '—';
    }
  }
  // 推断模式下 8 个生产按钮全部禁用 (生产由上位机控制)
  if (inferredMode) {
    ['btn-production-start', 'btn-production-step', 'btn-production-pause', 'btn-production-stop',
      'btn-production-retry', 'btn-production-reset', 'btn-production-part', 'btn-production-clamp',
    ].forEach(id => { $(id).disabled = true; });
  }
}

function sendProduction(cmd) {
  if (!send({ cmd })) logEvent({ level: 'error', msg: `未连接服务端，无法发送 ${cmd}` });
}

$('btn-production-start').onclick = () => sendProduction('production_start');
$('btn-production-step').onclick = () => sendProduction('production_step');
$('btn-production-pause').onclick = () => {
  if (inferredModeActive) return;
  const paused = productionSnapshot.paused === true || productionSnapshot.phase === 'Paused';
  sendProduction(paused ? 'production_resume' : 'production_pause');
};
$('btn-production-stop').onclick = () => { if (!inferredModeActive) sendProduction('production_stop'); };
$('btn-production-retry').onclick = () => sendProduction('production_retry');
$('btn-production-reset').onclick = () => sendProduction('production_reset');
$('btn-production-part').onclick = () => send({ cmd: 'production_confirm', signal: 'PART_PRESENT' });
$('btn-production-clamp').onclick = () => send({ cmd: 'production_confirm', signal: 'CLAMP_OK' });

// ---------------------------------------------------------------------------
// 3 轴模型创建
// ---------------------------------------------------------------------------

/** 读取面板输入 → 机器配置 */
function readFormConfig() {
  const num = (id, fallback) => {
    const v = parseFloat($(id).value);
    return Number.isFinite(v) ? v : fallback;
  };
  const d = DEFAULT_MACHINE;
  const xMin = num('cfg-xmin', d.xMin), xMax = num('cfg-xmax', d.xMax);
  const yMin = num('cfg-ymin', d.yMin), yMax = num('cfg-ymax', d.yMax);
  const zMin = num('cfg-zmin', d.zMin), zMax = num('cfg-zmax', d.zMax);
  if (xMax <= xMin || yMax <= yMin || zMax <= zMin) {
    logEvent({ level: 'error', msg: '行程配置无效: 上限必须大于下限' });
    return null;
  }
  return {
    type: $('machine-type').value,
    xMin, xMax, yMin, yMax, zMin, zMax,
    tableSize: num('cfg-table', d.tableSize),
    gantryHeight: num('cfg-height', d.gantryHeight),
    homeSensor: { x: (xMin + xMax) / 2, y: (yMin + yMax) / 2, z: (zMin + zMax) / 2 },
    limitNeg: { x: xMin + 2, y: yMin + 2, z: zMin + 2 },
    limitPos: { x: xMax - 2, y: yMax - 2, z: zMax - 2 },
    showWorkspace: $('chk-workspace').checked,
    showSensors: $('chk-sensors').checked,
    showLabels: $('chk-labels').checked,
  };
}

/** 用配置更新面板输入 */
function writeFormConfig(c) {
  $('machine-type').value = c.type || 'gantry';
  $('cfg-xmin').value = c.xMin; $('cfg-xmax').value = c.xMax;
  $('cfg-ymin').value = c.yMin; $('cfg-ymax').value = c.yMax;
  $('cfg-zmin').value = c.zMin; $('cfg-zmax').value = c.zMax;
  $('cfg-table').value = c.tableSize;
  $('cfg-height').value = c.gantryHeight;
  $('chk-workspace').checked = c.showWorkspace !== false;
  $('chk-sensors').checked = c.showSensors !== false;
  $('chk-labels').checked = c.showLabels !== false;
}

function updateMachineInfo(c) {
  const names = { gantry: '龙门式', cantilever: '悬臂式', movingTable: '工作台移动式' };
  $('machine-info').textContent =
    `${names[c.type] || c.type} · X[${c.xMin},${c.xMax}] Y[${c.yMin},${c.yMax}] Z[${c.zMin},${c.zMax}] · ` +
    `台面 ${c.tableSize} · 横梁 ${c.gantryHeight} · 三轴联动已启用`;
}

$('btn-build-machine').onclick = () => {
  const cfg = readFormConfig();
  if (!cfg) return;
  buildMachine(cfg);
  updateMachineInfo(getMachineConfig());
  focusWorkspace();
  logEvent({ level: 'ok', msg: `已创建 3 轴点胶机模型: ${cfg.type}, 三轴联动层级 Y→X→Z→针尖` });
};

// 显示开关
['chk-workspace', 'chk-sensors', 'chk-labels'].forEach(id => {
  $(id).addEventListener('change', () => {
    setVisibility({
      showWorkspace: $('chk-workspace').checked,
      showSensors: $('chk-sensors').checked,
      showLabels: $('chk-labels').checked,
    });
  });
});

// 同步配置到服务端 (让 3D 传感器标记位置 = 服务端实际触发位置)
$('btn-sync-config').onclick = () => {
  const cfg = readFormConfig();
  if (!cfg) return;
  const axes = [
    { name: 'x', min: cfg.xMin, max: cfg.xMax },
    { name: 'y', min: cfg.yMin, max: cfg.yMax },
    { name: 'z', min: cfg.zMin, max: cfg.zMax },
  ];
  axes.forEach(a => {
    send({
      type: 'config_axis', axis: a.name,
      travelMin: a.min, travelMax: a.max,
      homePos: cfg.homeSensor[a.name],
      limitNeg: cfg.limitNeg[a.name],
      limitPos: cfg.limitPos[a.name],
      homeSensor: cfg.homeSensor[a.name],
      homeVel: 20,
    });
  });
  logEvent({ level: 'ok', msg: '已将三轴行程/零点/传感器位置同步到服务端' });
};

$('btn-get-config').onclick = () => {
  send({ type: 'get_config' });
  logEvent({ level: 'info', msg: '已请求服务端轴配置' });
};

/** 服务端 config 响应 → 更新面板并重建模型 */
function applyServerConfig(msg) {
  if (!msg.axes || msg.axes.length < 3) return;
  const map = {};
  msg.axes.forEach(a => { map[a.name] = a; });
  const cur = getMachineConfig();
  const cfg = {
    ...cur,
    xMin: map.x?.travelMin ?? cur.xMin, xMax: map.x?.travelMax ?? cur.xMax,
    yMin: map.y?.travelMin ?? cur.yMin, yMax: map.y?.travelMax ?? cur.yMax,
    zMin: map.z?.travelMin ?? cur.zMin, zMax: map.z?.travelMax ?? cur.zMax,
    homeSensor: {
      x: map.x?.homeSensor ?? cur.homeSensor.x,
      y: map.y?.homeSensor ?? cur.homeSensor.y,
      z: map.z?.homeSensor ?? cur.homeSensor.z,
    },
    limitNeg: {
      x: map.x?.limitNeg ?? cur.limitNeg.x,
      y: map.y?.limitNeg ?? cur.limitNeg.y,
      z: map.z?.limitNeg ?? cur.limitNeg.z,
    },
    limitPos: {
      x: map.x?.limitPos ?? cur.limitPos.x,
      y: map.y?.limitPos ?? cur.limitPos.y,
      z: map.z?.limitPos ?? cur.limitPos.z,
    },
  };
  writeFormConfig(cfg);
  buildMachine(cfg);
  updateMachineInfo(getMachineConfig());
  logEvent({ level: 'ok', msg: '已按服务端轴配置重建 3 轴模型 (传感器标记已就位)' });
}

// ---------------------------------------------------------------------------
// 运动控制按钮
// ---------------------------------------------------------------------------
$('btn-home').onclick = () => send({ type: 'home' });
$('btn-estop').onclick = () => send({ type: 'estop' });
$('btn-reset').onclick = () => { send({ type: 'reset_alarm' }); hideAlert(); };
$('btn-run').onclick = () => send({ type: 'run' });
$('btn-valve').onclick = () => send({ type: 'valve', on: !targetState.valve });

// ---------------------------------------------------------------------------
// 胶阀选择 / 工艺参数 (四种点胶阀模拟)
// ---------------------------------------------------------------------------
const VALVE_PARAM_LABELS = {
  syringe: { pressure: '气压 kPa', freq: '频率 Hz (备用)' },
  pneumatic: { pressure: '气压 kPa', freq: '频率 Hz (备用)' },
  screw: { pressure: '转速 rpm', freq: '频率 Hz (备用)' },
  jet: { pressure: '胶量气压 kPa', freq: '喷射频率 Hz' },
};

document.querySelectorAll('.valve-btn').forEach(btn => {
  btn.onclick = () => send({ type: 'valve_select', kind: btn.dataset.kind });
});

$('btn-vp-apply').onclick = () => {
  send({
    type: 'valve_params',
    pressureKpa: parseFloat($('vp-pressure').value) || 0,
    dispenseTimeMs: parseFloat($('vp-time').value) || 50,
    vacuumKpa: parseFloat($('vp-vacuum').value) || 0,
    frequencyHz: parseFloat($('vp-freq').value) || 100,
    temperatureC: parseFloat($('vp-temp').value) || 25,
    channel: parseInt($('vp-channel').value) || 1,
  });
};

function setInputValue(id, value) {
  const el = $(id);
  if (el && document.activeElement !== el) el.value = value;   // 不打断正在输入的焦点
}

function renderValvePanel(info) {
  // 选中态
  document.querySelectorAll('.valve-btn').forEach(btn => {
    btn.classList.toggle('active', btn.dataset.kind === info.kind);
  });

  // 基本信息
  const mode = info.isContact ? '接触式' : `非接触式 · 喷嘴距基板 ${info.standoffMm}mm`;
  const extra = info.discreteDots ? ` · 频率上限 ${info.maxFrequencyHz}Hz` : '';
  $('valve-info').textContent = `${info.displayName} (${info.englishName}) · ${mode}${extra}`;

  // 参数语义随阀类型变化
  const labels = VALVE_PARAM_LABELS[info.kind] || VALVE_PARAM_LABELS.syringe;
  $('vp-pressure-label').textContent = labels.pressure;
  $('vp-freq-label').textContent = labels.freq;
  const p = info.params || {};
  setInputValue('vp-pressure', p.pressureKpa);
  setInputValue('vp-time', p.dispenseTimeMs);
  setInputValue('vp-vacuum', p.vacuumKpa);
  setInputValue('vp-freq', p.frequencyHz);
  setInputValue('vp-temp', p.temperatureC);
  setInputValue('vp-channel', p.channel);

  // 动态状态 (各阀特有的物理量)
  const dyn = [];
  dyn.push(`出胶 ${info.flowActualMm3PerSec} mm³/s`);
  dyn.push(info.effectiveOpen ? '出胶中' : '关闭');
  const x = info.extra || {};
  if (info.kind === 'syringe') {
    dyn.push(x.stringing ? `拖尾 ${x.tailFlowMm3PerSec} mm³/s (拉丝)` : '无拖尾');
  } else if (info.kind === 'pneumatic') {
    dyn.push(`回吸强度 ${x.suckbackStrength ?? 0}`);
    dyn.push(x.cleanCutoff ? '断胶干净' : (x.tailFlowMm3PerSec > 0.05 ? `拖尾 ${x.tailFlowMm3PerSec}` : '轻微拖尾'));
  } else if (info.kind === 'screw') {
    dyn.push(`电机 ${x.rpmActual ?? 0} / ${x.targetRpm ?? 0} rpm`);
  } else if (info.kind === 'jet') {
    dyn.push(`已喷射 ${x.shotCount ?? 0} 点 · 单点 ${x.shotVolumeMm3} mm³`);
    dyn.push(x.tempOk ? `温度达标 (${p.temperatureC}℃)` : `温度未达标 (${p.temperatureC}℃ < ${x.minJetTempC}℃)`);
  }
  if (info.manualFlowOverride) dyn.push(`手动流量覆盖 ${info.manualFlowOverride} mm³/s`);
  $('valve-status').textContent = dyn.join(' · ');
}
$('btn-ptp').onclick = () => {
  send({
    type: 'ptp',
    axis: $('ptp-axis').value,
    pos: parseFloat($('ptp-pos').value) || 0,
  });
};

// 点动按钮
document.querySelectorAll('[data-axis]').forEach(btn => {
  const stop = () => send({ type: 'jog', axis: btn.dataset.axis, dir: 0 });
  btn.addEventListener('mousedown', () => send({ type: 'jog', axis: btn.dataset.axis, dir: parseInt(btn.dataset.dir) }));
  btn.addEventListener('mouseup', stop);
  btn.addEventListener('mouseleave', stop);
});

// 视图 / 胶路
$('btn-reset-view').onclick = () => resetView();
$('btn-clear-trail').onclick = () => clearTrail();

// STL 文件上传 (前端 3D 预览)
$('file-stl').addEventListener('change', (e) => {
  const file = e.target.files[0];
  if (file) {
    loadStlModel(file);
    logEvent({ level: 'info', msg: `已加载独立本地预览: ${file.name} (居中缩放贴台，不影响生产模型与路径)` });
  }
});
$('btn-clear-model').onclick = () => clearModel();

// 报警弹窗
$('btn-alert-reset').onclick = () => { send({ type: 'reset_alarm' }); hideAlert(); };

function showAlert(msg) {
  $('collision-msg').textContent = msg;
  $('collision-alert').classList.remove('hidden');
}
function hideAlert() {
  $('collision-alert').classList.add('hidden');
}

function logEvent(event) {
  const logDiv = $('log');
  const line = document.createElement('div');
  const level = event.level || 'info';
  line.className = level;
  const time = new Date().toLocaleTimeString();
  if (event.type === 'zones') {
    const list = $('zone-list');
    list.innerHTML = '';
    event.zones.forEach(z => {
      const div = document.createElement('div');
      div.className = 'zone-item';
      div.textContent = `${z.name}: X[${z.xMin}~${z.xMax}] Y[${z.yMin}~${z.yMax}] Z[${z.zMin}~${z.zMax}]`;
      list.appendChild(div);
    });
    return;
  }
  line.textContent = `[${time}] [${level}] ${event.msg}`;
  logDiv.appendChild(line);
  logDiv.scrollTop = logDiv.scrollHeight;
  while (logDiv.children.length > 50) logDiv.removeChild(logDiv.firstChild);
}

// 初始化面板显示
writeFormConfig(getMachineConfig());
updateMachineInfo(getMachineConfig());
renderProduction();

// ---- 平滑插值主循环 ----
function animate() {
  requestAnimationFrame(animate);
  const alpha = 0.25;   // 指数平滑 (60fps 渲染 / 30Hz 状态)
  displayState.x += (targetState.x - displayState.x) * alpha;
  displayState.y += (targetState.y - displayState.y) * alpha;
  displayState.z += (targetState.z - displayState.z) * alpha;
  displayState.a += (targetState.a - displayState.a) * alpha;
  displayState.c += (targetState.c - displayState.c) * alpha;
  displayState.toolLen = targetState.toolLen;
  displayState.valve = targetState.valve;
  updatePositions(displayState.x, displayState.y, displayState.z, displayState.valve,
    displayState.a, displayState.c, displayState.toolLen, latestGlue);
}
animate();

// 胶水模拟面板: 胶宽/连续出胶/溢胶/流量 + 工件世界传感器
function renderGluePanel(glue, world) {
  const glueEl = $('glue-status');
  if (glueEl) {
    if (!glue) {
      glueEl.textContent = '胶水模拟: —';
      glueEl.className = 'glue-status';
    } else {
      glueEl.textContent = `胶水模拟: 胶宽 ${glue.beadWidthMm?.toFixed(1) ?? '—'}mm · ` +
        `连续出胶 ${glue.openSec?.toFixed(1) ?? '0.0'}s · 流量 ${glue.flow ?? '—'}mm³/s` +
        (glue.overflowing ? ' · ⚠溢胶' : '') +
        (glue.overflowCount ? ` (累计 ${glue.overflowCount} 次)` : '');
      glueEl.className = 'glue-status' + (glue.overflowing ? ' overflowing' : '');
    }
  }
  const worldEl = $('world-status');
  if (worldEl && world) {
    worldEl.textContent = `工件世界: ${world.partPresent ? '已到位' : '未到位'}` +
      `${world.loading ? ' (上料中)' : ''}${world.unloading ? ' (下料中)' : ''} · ` +
      `夹紧 ${world.clampOk ? '已夹紧' : '未夹紧'}`;
  }
}
