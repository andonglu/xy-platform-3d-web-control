# -*- coding: utf-8 -*-
# 多设备隔离端到端验证: WS 握手 / 状态广播 / 机型轴防护 / 端口隔离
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
    fin, opcode = hdr[0] & 0x80, hdr[0] & 0x0F
    ln = hdr[1] & 0x7F
    if ln == 126:
        ln = struct.unpack('>H', s.recv(2))[0]
    elif ln == 127:
        ln = struct.unpack('>Q', s.recv(8))[0]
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

def recv_until(s, pred, timeout=6):
    s.settimeout(timeout)
    t0 = time.time()
    while time.time() - t0 < timeout:
        op, data = recv_frame(s)
        if op is None: return None
        if op == 0x1:
            msg = json.loads(data)
            if pred(msg): return msg
    return None

results = []
def check(name, ok, detail=''):
    results.append((name, ok, detail))
    print(('PASS' if ok else 'FAIL'), name, detail)

# 1. 五轴设备: 握手 + hello + 30Hz state + rtcp 可用
s5 = ws_connect(8530)
op, data = recv_frame(s5)
hello = json.loads(data)
check('五轴握手+hello', op == 1 and hello.get('type') == 'hello')
state = recv_until(s5, lambda m: m.get('type') == 'state')
check('五轴状态广播', state is not None and 'a' in state and 'c' in state,
      f"axes a={state['a']['pos']} c={state['c']['pos']}" if state else '')
send_text(s5, {'type': 'rtcp', 'on': True})
ev = recv_until(s5, lambda m: m.get('type') == 'event' and 'RTCP' in str(m.get('msg', '')))
check('五轴 RTCP 开启', ev is not None, ev['msg'][:40] if ev else '')
send_text(s5, {'type': 'ptp', 'axis': 'a', 'pos': 10})
time.sleep(0.3)
st2 = recv_until(s5, lambda m: m.get('type') == 'state' and abs(m['a']['pos'] - 10) < 2)
check('五轴 A 轴 PTP 运动', st2 is not None, f"A→{st2['a']['pos']}" if st2 else '')

# 2. 三轴(龙门)设备: 握手 + state 无 A/C 实轴 + A 轴被拒 + RTCP 被拒
s3 = ws_connect(8531)
op, data = recv_frame(s3)
check('龙门握手+hello', op == 1 and json.loads(data).get('type') == 'hello')
state3 = recv_until(s3, lambda m: m.get('type') == 'state')
check('龙门状态广播(3轴)', state3 is not None and state3['a']['pos'] == 0 and state3['c']['pos'] == 0)
send_text(s3, {'type': 'ptp', 'axis': 'a', 'pos': 30})
ev3 = recv_until(s3, lambda m: m.get('type') == 'event' and '无轴' in str(m.get('msg', '')))
check('龙门拒绝 A 轴', ev3 is not None, ev3['msg'][:40] if ev3 else '')
send_text(s3, {'type': 'rtcp', 'on': True})
ev3b = recv_until(s3, lambda m: m.get('type') == 'event' and 'RTCP' in str(m.get('msg', '')))
check('龙门拒绝 RTCP', ev3b is not None and '不支持' in ev3b['msg'], ev3b['msg'][:40] if ev3b else '')
send_text(s3, {'type': 'ptp', 'axis': 'x', 'pos': 42.5})
st3 = recv_until(s3, lambda m: m.get('type') == 'state' and abs(m['x']['pos'] - 42.5) < 2, timeout=8)
check('龙门 X 轴 PTP 运动', st3 is not None, f"X→{st3['x']['pos']}" if st3 else '')

# 3. 未启动设备端口无监听 (cantilever 8532)
try:
    socket.create_connection(('localhost', 8532), timeout=1).close()
    check('未启动设备端口拒连', False, '8532 居然可连接')
except OSError:
    check('未启动设备端口拒连', True, '8532 连接被拒绝 = 上位机无法连上')

# 4. 停止龙门, 五轴不受影响
import urllib.request
urllib.request.urlopen(urllib.request.Request('http://localhost:8600/api/devices/gantry/stop', method='POST'), timeout=5).read()
time.sleep(1.5)
send_text(s5, {'type': 'ptp', 'axis': 'y', 'pos': -33})
st5 = recv_until(s5, lambda m: m.get('type') == 'state' and abs(m['y']['pos'] + 33) < 2, timeout=8)
check('停龙门后五轴仍正常', st5 is not None, f"five-axis Y→{st5['y']['pos']}" if st5 else '')
try:
    socket.create_connection(('localhost', 8531), timeout=1).close()
    check('龙门端口已释放', False)
except OSError:
    check('龙门端口已释放', True)

s5.close(); s3.close()
ok = sum(1 for r in results if r[1]); print(f"\n== {ok}/{len(results)} 通过 ==")
sys.exit(0 if ok == len(results) else 1)
