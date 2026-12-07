# -*- coding: utf-8 -*-
# 生产阶段诊断: 重新同步(配方已持久化则跳过) -> start -> 打印全部消息 45s
import socket, base64, os, json, struct, time, math, sys
exec(open(os.path.join(os.path.dirname(os.path.abspath(__file__)), 'tests-gantry-production.py'), encoding='utf-8').read().split("# ---- 4.")[0])

# 配方已在上一轮同步并持久化, 直接重试 start; 若 ack 提示修订不匹配则重同步
send_text(s, {'type':'production_start','cmd':'production_start','projectId':'gantry-demo','revision':1})
t0 = time.time()
while time.time() - t0 < 45:
    try:
        m = recv_msg(s, timeout=10)
    except Exception as e:
        print('  recv err', e); break
    if m is None: print('  [连接断开]'); break
    t = m.get('type')
    if t == 'state':
        continue  # 30Hz 状态太密, 跳过
    print(f"  [{time.time()-t0:5.1f}s] {json.dumps(m, ensure_ascii=False)[:160]}")
s.close()
