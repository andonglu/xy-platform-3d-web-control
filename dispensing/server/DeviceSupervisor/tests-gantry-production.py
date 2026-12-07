# -*- coding: utf-8 -*-
# 龙门上位机完整流程无头验证: 模型上传 -> 生产配置 -> 连续生产(批次3)
# 与 GantryHost 上位机走完全相同的 WS 指令序列
import socket, base64, os, json, struct, time, math, sys, urllib.request

# ---- 内联最小 WS 工具 (避免 import 触发隔离测试模块的执行) ----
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

PORT = 8531
CHUNK = 49152

def recv_msg(s, timeout=8):
    s.settimeout(timeout)
    op, data = recv_frame(s)
    if op is None: return None
    return json.loads(data)

def wait_for(s, pred, timeout=8):
    t0 = time.time()
    while time.time() - t0 < timeout:
        m = recv_msg(s)
        if m is None: return None
        if pred(m): return m
    return None

# ---- 1. 连 gantry 设备 ----
s = ws_connect(PORT)
m = recv_msg(s); assert m['type'] == 'hello', m
print('PASS 连接握手')

# ---- 2. 上传平板工件模型 (与上位机 PlateWorkpiece 相同的 684 字节二进制 STL) ----
def plate_stl():
    W, D, H = 120.0, 80.0, 6.0
    v = [(-W/2,-D/2,0),(W/2,-D/2,0),(W/2,D/2,0),(-W/2,D/2,0),
         (-W/2,-D/2,H),(W/2,-D/2,H),(W/2,D/2,H),(-W/2,D/2,H)]
    faces = [(4,5,6,7,(0,0,1)),(0,3,2,1,(0,0,-1)),(0,1,5,4,(0,-1,0)),
             (1,2,6,5,(1,0,0)),(2,3,7,6,(0,1,0)),(3,0,4,7,(-1,0,0))]
    tris = []
    for a,b,c,d,n in faces:
        tris.append((n, v[a], v[b], v[c]))
        tris.append((n, v[a], v[c], v[d]))
    out = bytearray(80)
    out += struct.pack('<I', len(tris))
    for n, a, b, c in tris:
        for p in (n, a, b, c):
            out += struct.pack('<fff', *p)
        out += b'\x00\x00'
    return bytes(out)

stl = plate_stl()
sha = __import__('hashlib').sha256(stl).hexdigest()
chunks = [stl[i:i+CHUNK] for i in range(0, len(stl), CHUNK)]
send_text(s, {'type':'model_begin','cmd':'model_begin','modelId':'mdl-gantry-plate',
              'fileName':'gantry-plate-120x80-6.stl','unit':'mm','sha256':sha,
              'totalBytes':len(stl),'totalChunks':len(chunks)})
ack = wait_for(s, lambda m: m.get('type')=='model_ack'); assert ack and ack['ok'], ack
for i, ch in enumerate(chunks):
    send_text(s, {'type':'model_chunk','cmd':'model_chunk','modelId':'mdl-gantry-plate',
                  'index':i,'data':base64.b64encode(ch).decode()})
    ack = wait_for(s, lambda m: m.get('type')=='model_ack'); assert ack and ack['ok'], ack
send_text(s, {'type':'model_commit','cmd':'model_commit','modelId':'mdl-gantry-plate'})
ack = wait_for(s, lambda m: m.get('type')=='model_ack'); assert ack and ack['ok'], ack
print(f'PASS 工件模型上传 ({len(stl)}B / {len(chunks)}分片)')

# ---- 3. 生产配置: 下枪 -> 圆(R25,Z8) -> 抬枪, 批次 3 ----
circle = [[25*math.cos(2*math.pi*i/64), 25*math.sin(2*math.pi*i/64), 8.0] for i in range(65)]
steps = [
  {'kind':'dispense','points':[[0,0,30],[0,0,8]],'feed':80,'valveOn':False},
  {'kind':'dispense','points':circle,'feed':60,'valveOn':True},
  {'kind':'dispense','points':[[0,0,8],[0,0,30]],'feed':80,'valveOn':False},
]
cfg = {
  'projectId':'gantry-demo','name':'龙门连续点胶工程',
  'fixture':{'name':'A 号定位夹具','machinePose':{'x':0,'y':0,'z':0},'fixing':'定位销 + 气动压紧',
             'partSignal':'PART_PRESENT','clampSignal':'CLAMP_OK','autoPartConfirm':True,'autoClampConfirm':True},
  'placement':{'relativePose':{'x':0,'y':0,'z':6},'scale':1,'flipNormals':False},
  'loading':{'pickPose':{'x':-110,'y':-110,'z':0},'unloadPose':{'x':110,'y':-110,'z':0},
             'approachMm':30,'liftMm':50,'actionDelayMs':300,'batchCount':3},
  'fullProduction':True,
}
send_text(s, {'type':'production_config','cmd':'production_config','projectId':'gantry-demo',
              'revision':1,'modelId':'mdl-gantry-plate','config':cfg,'steps':steps})
ack = wait_for(s, lambda m: m.get('type')=='production_ack', timeout=15)
assert ack and ack['ok'], ack
print('PASS 生产配置同步 (批次 3)')

# ---- 4. 开始连续生产, 轮询快照直到 3/3 完成 ----
send_text(s, {'type':'production_start','cmd':'production_start','projectId':'gantry-demo','revision':1})
t0 = time.time()
last = None
done = False
while time.time() - t0 < 90:
    m = recv_msg(s, timeout=10)
    if m is None: break
    if m.get('type') == 'production' or 'phase' in m or m.get('type') == 'state':
        snap = m.get('production') if m.get('type')=='state' else m
        if snap and 'phase' in snap:
            key = (snap['phase'], snap['completedCount'], snap['pieceIndex'])
            if key != last:
                last = key
                print(f"  [{time.time()-t0:5.1f}s] 阶段={snap['phase']:<14} 完成={snap['completedCount']}/"
                      f"{snap['batchCount']} 工件={'Y' if snap['partPresent'] else 'N'}"
                      f" 夹紧={'Y' if snap['clamped'] else 'N'} 进度={snap['progress']*100:4.0f}%")
            if snap['completedCount'] >= 3 and snap['phase'] in ('Idle','Completed'):
                done = True
                break
        if m.get('type')=='event' and m.get('level')=='error':
            print('  服务端错误:', m['msg']); break
print('PASS 连续生产 3 批次完成' if done else 'FAIL 生产未完成/超时')
s.close()
sys.exit(0 if done else 1)
