# -*- coding: utf-8 -*-
# 设备原语层端到端验证: line 运动队列/move_done · IO 上下料闭环 · 夹紧 · 胶水溢胶模拟
# 服务端只提供设备能力; 本脚本模拟上位机行为 (命令+等待传感器)。
import socket, base64, os, json, struct, time, sys

def ws_connect(port):
    s = socket.create_connection(('localhost', port), timeout=5)
    key = base64.b64encode(os.urandom(16)).decode()
    req = (f"GET /ws HTTP/1.1\r\nHost: localhost:{port}\r\nUpgrade: websocket\r\n"
           f"Connection: Upgrade\r\nSec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\n\r\n")
    s.sendall(req.encode())
    resp = b''
    while b'\r\n\r\n' not in resp:
        resp += s.recv(1024)
    assert b'101' in resp.split(b'\r\n')[0], f'handshake failed: {resp[:80]}'
    return s

def recv_frame(s):
    hdr = s.recv(2)
    if len(hdr) < 2: return None, None
    opcode = hdr[0] & 0x0F
    ln = hdr[1] & 0x7F
    if ln == 126: ln = struct.unpack('>H', s.recv(2))[0]
    elif ln == 127: ln = struct.unpack('>Q', s.recv(8))[0]
    data = b''
    while len(data) < ln:
        chunk = s.recv(ln - len(data))
        if not chunk: break
        data += chunk
    return opcode, data

def send_text(s, obj):
    payload = json.dumps(obj).encode()
    mask = os.urandom(4)
    masked = bytes(b ^ mask[i % 4] for i, b in enumerate(payload))
    ln = len(payload)
    if ln < 126: head = struct.pack('BB', 0x81, 0x80 | ln)
    elif ln <= 0xFFFF: head = struct.pack('>BBH', 0x81, 0x80 | 126, ln)
    else: head = struct.pack('>BBQ', 0x81, 0x80 | 127, ln)
    s.sendall(head + mask + masked)

class Session:
    def __init__(self, port):
        self.s = ws_connect(port)
        self.state = {}
        self.events = []
        self.move_dones = []
    def pump(self, duration):
        t0 = time.time()
        self.s.settimeout(0.2)
        while time.time() - t0 < duration:
            try: op, data = recv_frame(self.s)
            except socket.timeout: continue
            except OSError: break
            if op is None: break
            if op == 0x1:
                msg = json.loads(data)
                if msg.get('type') == 'state': self.state = msg
                elif msg.get('type') == 'event': self.events.append(msg)
                elif msg.get('type') == 'move_done': self.move_dones.append(msg['seq'])
    def cmd(self, obj): send_text(self.s, obj)
    def wait_for(self, pred, timeout=10, label=''):
        t0 = time.time()
        while time.time() - t0 < timeout:
            if pred(self.state): return True
            self.pump(0.25)
        print(f'  超时等待: {label}, 最近state={json.dumps(self.state.get("world", {}), ensure_ascii=False)}')
        return False

results = []
def check(name, ok, detail=''):
    results.append((name, ok))
    print(('PASS' if ok else 'FAIL'), name, detail)

c = Session(8531)
c.pump(1.0)

# 1. 世界参数 + 出胶流量 (上位机工艺参数)
c.cmd({'type': 'world_config',
       'pick': {'x': -110, 'y': -110, 'z': 0}, 'unload': {'x': 110, 'y': -110, 'z': 0},
       'fixture': {'x': 0, 'y': 0, 'z': 6}, 'approachMm': 30, 'liftMm': 50, 'actionDelayMs': 300})
c.cmd({'type': 'glue_flow', 'mm3PerSec': 20})
c.pump(0.5)
check('world/glue 配置接受', c.wait_for(lambda st: st.get('glue', {}).get('flow') == 20, 3, 'glue.flow'))

# 2. line 运动队列 + move_done 回显
c.cmd({'type': 'line', 'x': 10, 'y': 20, 'z': 30, 'feed': 100, 'seq': 1})
ok = False
t0 = time.time()
while time.time() - t0 < 10:
    c.pump(0.3)
    if 1 in c.move_dones: ok = True; break
check('line #1 move_done 回显', ok, f'pos=({c.state.get("x",{}).get("pos")},{c.state.get("y",{}).get("pos")},{c.state.get("z",{}).get("pos")})')

# 3. FIFO 顺序: 连续 3 条 line, move_done 顺序应为 2,3,4
for i, (x, y) in enumerate([(0, 0), (-30, 40), (10, 20)], start=2):
    c.cmd({'type': 'line', 'x': x, 'y': y, 'z': 30, 'feed': 150, 'seq': i})
t0 = time.time()
while time.time() - t0 < 15 and len(c.move_dones) < 4:
    c.pump(0.3)
order = [s for s in c.move_dones if s in (2, 3, 4)]
check('FIFO 队列顺序执行', order == [2, 3, 4], f'order={order}')

# 4. 上料闭环: 命令 loader_pick -> part_present 传感器
check('上料前无工件', c.state.get('world', {}).get('partPresent') == False)
c.cmd({'type': 'io_write', 'id': 'loader_pick', 'on': True})
check('上料: 到位传感器', c.wait_for(lambda st: st.get('world', {}).get('partPresent') == True, 8, 'partPresent'))
c.cmd({'type': 'io_write', 'id': 'loader_pick', 'on': False})

# 5. 夹紧闭环
c.cmd({'type': 'io_write', 'id': 'clamp_cmd', 'on': True})
check('夹紧: 夹紧到位传感器', c.wait_for(lambda st: st.get('world', {}).get('clampOk') == True, 5, 'clampOk'))
check('io 回写 partPresent/clampOk',
      c.state.get('io', {}).get('partPresent') == True and c.state.get('io', {}).get('clampOk') == True)

# 6. 胶水模拟: 阀开 7s (静止) -> 胶宽增长 -> 溢胶
c.cmd({'type': 'valve', 'on': True})
c.pump(0.3)
w0 = c.state.get('glue', {}).get('beadWidthMm')
time.sleep(7.5)
c.pump(0.5)
g = c.state.get('glue', {})
check('连续开阀胶宽增长', g.get('beadWidthMm', 0) >= 5.5, f'width={g.get("beadWidthMm")} openSec={g.get("openSec")}')
check('溢胶报警触发', g.get('overflowing') == True and c.state.get('io', {}).get('glueOverflow') == True,
      f'overflowCount={g.get("overflowCount")}')
check('溢胶事件广播', any('溢胶' in e.get('msg', '') for e in c.events))
c.cmd({'type': 'valve', 'on': False})
c.pump(0.5)
g2 = c.state.get('glue', {})
check('关阀断胶复位', g2.get('overflowing') == False and g2.get('openSec', 99) < 0.5, f'openSec={g2.get("openSec")}')

# 7. 松夹 + 下料闭环
c.cmd({'type': 'io_write', 'id': 'clamp_cmd', 'on': False})
check('松夹', c.wait_for(lambda st: st.get('world', {}).get('clampOk') == False, 5, 'unclamp'))
c.cmd({'type': 'io_write', 'id': 'loader_unload', 'on': True})
check('下料: 工件移出', c.wait_for(lambda st: st.get('world', {}).get('partPresent') == False, 8, 'unload'))
c.cmd({'type': 'io_write', 'id': 'loader_unload', 'on': False})

# 8. 传感器只读: 手动写 part_present 应被拒绝
c.cmd({'type': 'io_write', 'id': 'part_present', 'on': True})
c.pump(0.5)
check('传感器输入拒绝手动写入', any('只读' in e.get('msg', '') or '传感器' in e.get('msg', '') for e in c.events))

print()
failed = [n for n, ok in results if not ok]
print(f'共 {len(results)} 项, 失败 {len(failed)} 项', ('' if not failed else ': ' + ', '.join(failed)))
sys.exit(1 if failed else 0)
