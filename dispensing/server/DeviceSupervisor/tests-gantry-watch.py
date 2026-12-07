# -*- coding: utf-8 -*-
# 生产完成观察: 连上 -> 等当前生产跑完, 打印阶段跃迁
import os, json, time, sys
exec(open(os.path.join(os.path.dirname(os.path.abspath(__file__)), 'tests-gantry-production.py'), encoding='utf-8').read().split("# ---- 2.")[0])

s = ws_connect(8531)
m = recv_msg(s); assert m['type'] == 'hello'
last = None
t0 = time.time()
limit = float(sys.argv[1]) if len(sys.argv) > 1 else 240
while time.time() - t0 < limit:
    try:
        m = recv_msg(s, timeout=15)
    except Exception:
        continue
    if m is None: break
    if m.get('type') != 'production': continue
    key = (m['phase'], m['completedCount'], m['pieceIndex'])
    if key != last:
        last = key
        print(f"  [{time.time()-t0:6.1f}s] {m['phase']:<14} 完成 {m['completedCount']}/{m['batchCount']} "
              f"件{m['pieceIndex']} 进度 {m['progress']*100:5.1f}%"
              + (f"  ⚠{m['error']}" if m.get('error') else ''))
    if m['completedCount'] >= 3 and m['phase'] in ('Idle', 'Completed'):
        print(f"== 3 批次全部完成, 用时 {time.time()-t0:.0f}s ==")
        s.close(); sys.exit(0)
print("== 超时未看到完成 ==")
s.close(); sys.exit(1)
