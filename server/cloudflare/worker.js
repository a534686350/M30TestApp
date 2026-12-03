/**
 * M30 总控制台 —— Cloudflare Workers + D1 版（免费额度：每天 10 万请求 / 10 万行写入）
 *
 * 兼容现有程序的「站点上报」协议，程序端一行都不用改：
 *   POST {HubUrl}/api/report
 *   Header: X-Station-Token: <令牌>
 *   Body:   { stationId, name, version, state, plan, model, batch, step,
 *             startedAt, elapsed, tempPoint, pressurePoint, progress, alarms,
 *             slots: { total, ok, warn, err }, slotDetails?: [...], metrics?: [...],
 *             extra: { note, machine } }
 *
 * 路由：
 *   GET  /                 看板（卡片列表，5 秒自动刷新）
 *   GET  /s/<站点ID>        单站详情（工位明细 + 指标）
 *   GET  /api/stations      看板数据（JSON）
 *   POST /api/report        接收上报
 */

export default {
  async fetch(request, env) {
    const url = new URL(request.url);

    if (url.pathname === '/api/report') {
      if (request.method !== 'POST') return json({ ok: false, error: 'POST only' }, 405);
      return handleReport(request, env);
    }
    if (url.pathname === '/api/stations') return handleStations(env);
    if (url.pathname === '/') return html(boardPage());
    if (url.pathname.startsWith('/s/')) return handleDetail(decodeURIComponent(url.pathname.slice(3)), env);
    return new Response('Not found', { status: 404 });
  },
};

// ─── 上报接收 ────────────────────────────────────────────────────────────────

async function handleReport(request, env) {
  // 令牌校验：没配 HUB_TOKEN 就放行（先跑通再收紧）
  const expected = env.HUB_TOKEN || '';
  const got = request.headers.get('X-Station-Token') || '';
  if (expected && got !== expected) return json({ ok: false, error: 'bad token' }, 401);

  let p;
  try { p = await request.json(); } catch { return json({ ok: false, error: 'bad json' }, 400); }

  const id = String(p.stationId || '').trim();
  if (!id) return json({ ok: false, error: 'stationId required' }, 400);

  const s = p.slots || {};
  const now = new Date().toISOString();

  await env.DB.prepare(
    `INSERT INTO station (id,name,version,state,plan,model,batch,step,started_at,elapsed,
                          temp_point,pressure_point,progress,alarms,
                          slot_total,slot_ok,slot_warn,slot_err,note,machine,updated_at)
     VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)
     ON CONFLICT(id) DO UPDATE SET
       name=excluded.name, version=excluded.version, state=excluded.state,
       plan=excluded.plan, model=excluded.model, batch=excluded.batch,
       step=excluded.step, started_at=excluded.started_at, elapsed=excluded.elapsed,
       temp_point=excluded.temp_point, pressure_point=excluded.pressure_point,
       progress=excluded.progress, alarms=excluded.alarms,
       slot_total=excluded.slot_total, slot_ok=excluded.slot_ok,
       slot_warn=excluded.slot_warn, slot_err=excluded.slot_err,
       note=excluded.note, machine=excluded.machine, updated_at=excluded.updated_at`
  ).bind(
    id,
    String(p.name || id),
    String(p.version || ''),
    String(p.state || ''),
    String(p.plan || ''),
    String(p.model || ''),
    String(p.batch || ''),
    String(p.step || ''),
    String(p.startedAt || ''),
    String(p.elapsed || ''),
    String(p.tempPoint || ''),
    String(p.pressurePoint || ''),
    Number(p.progress) || 0,
    Number(p.alarms) || 0,
    Number(s.total) || 0,
    Number(s.ok) || 0,
    Number(s.warn) || 0,
    Number(s.err) || 0,
    String((p.extra && p.extra.note) || ''),
    String((p.extra && p.extra.machine) || ''),
    now
  ).run();

  // 明细只在变化时带上来 → 有就整体替换，没有就沿用上一份
  if (Array.isArray(p.slotDetails)) {
    await env.DB.prepare('DELETE FROM slot_detail WHERE station_id=?').bind(id).run();
    if (p.slotDetails.length) {
      const stmts = p.slotDetails.map(x => env.DB.prepare(
        'INSERT OR REPLACE INTO slot_detail (station_id,slot,serial,state,note) VALUES (?,?,?,?,?)'
      ).bind(id, String(x.slot || ''), String(x.serial || ''), String(x.state || ''), String(x.note || '')));
      await env.DB.batch(stmts);
    }
  }

  if (Array.isArray(p.metrics)) {
    await env.DB.prepare('DELETE FROM metric WHERE station_id=?').bind(id).run();
    if (p.metrics.length) {
      const stmts = p.metrics.map(x => env.DB.prepare(
        'INSERT OR REPLACE INTO metric (station_id,name,value,lim,result) VALUES (?,?,?,?,?)'
      ).bind(id, String(x.name || ''), String(x.value || ''), String(x.limit || ''), String(x.result || '')));
      await env.DB.batch(stmts);
    }
  }

  return json({ ok: true, at: now });
}

// ─── 数据查询 ────────────────────────────────────────────────────────────────

async function handleStations(env) {
  const { results } = await env.DB.prepare(
    'SELECT * FROM station ORDER BY updated_at DESC'
  ).all();
  return json({ ok: true, stations: results || [] });
}

async function handleDetail(id, env) {
  const st = await env.DB.prepare('SELECT * FROM station WHERE id=?').bind(id).first();
  if (!st) return html(simplePage('没找到这个站点', '站点标识：' + esc(id)));

  const slots = await env.DB.prepare(
    'SELECT * FROM slot_detail WHERE station_id=? ORDER BY CAST(REPLACE(slot,"Slot","") AS INTEGER)'
  ).bind(id).all();
  const metrics = await env.DB.prepare(
    'SELECT * FROM metric WHERE station_id=? ORDER BY name'
  ).bind(id).all();

  return html(detailPage(st, slots.results || [], metrics.results || []));
}

// ─── 页面 ────────────────────────────────────────────────────────────────────

const BASE_CSS = `
:root{
  --bg:#101828; --card:#17212F; --line:#26364C; --text:#E6EDF7; --muted:#8CA0B8;
  --accent:#3B82F6; --ok:#10B981; --warn:#F59E0B; --err:#EF4444;
}
*{box-sizing:border-box}
body{margin:0;background:var(--bg);color:var(--text);
  font-family:"Microsoft YaHei","Segoe UI",system-ui,sans-serif;font-size:14px}
header{display:flex;align-items:center;gap:12px;padding:14px 20px;
  border-bottom:1px solid var(--line);background:var(--card);position:sticky;top:0;z-index:9}
header h1{font-size:16px;margin:0;font-weight:600}
header .sub{color:var(--muted);font-size:12px}
main{padding:16px 20px 40px;max-width:1400px;margin:0 auto}
.grid{display:grid;gap:12px;grid-template-columns:repeat(auto-fill,minmax(320px,1fr))}
.card{background:var(--card);border:1px solid var(--line);border-radius:10px;padding:14px}
.card h2{font-size:14px;margin:0 0 8px;display:flex;align-items:center;gap:8px}
.dot{width:8px;height:8px;border-radius:50%;background:var(--muted);flex:none}
.dot.running{background:var(--ok);box-shadow:0 0 8px var(--ok)}
.dot.paused{background:var(--warn)}
.dot.error{background:var(--err)}
.dot.done{background:var(--accent)}
.kv{display:grid;grid-template-columns:76px 1fr;gap:4px 8px;font-size:12.5px;color:var(--muted)}
.kv b{color:var(--text);font-weight:500}
.bar{height:6px;background:#0E1622;border-radius:3px;overflow:hidden;margin:10px 0 8px}
.bar i{display:block;height:100%;background:var(--accent);border-radius:3px;transition:width .4s}
.stats{display:flex;gap:10px;font-size:12px;color:var(--muted)}
.stats span b{font-size:14px}
.ok{color:var(--ok)} .warn{color:var(--warn)} .err{color:var(--err)}
a{color:var(--accent);text-decoration:none}
table{width:100%;border-collapse:collapse;font-size:12.5px}
th,td{text-align:left;padding:6px 8px;border-bottom:1px solid var(--line)}
th{color:var(--muted);font-weight:500;position:sticky;top:57px;background:var(--bg)}
.empty{color:var(--muted);padding:40px;text-align:center}
`;

function boardPage() {
  return `<!doctype html><html lang="zh-CN"><head>
<meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>M30 总控制台</title><style>${BASE_CSS}</style></head><body>
<header>
  <h1>M30 总控制台</h1>
  <span class="sub" id="sub">加载中…</span>
</header>
<main><div class="grid" id="grid"><div class="empty">加载中…</div></div></main>
<script>
const STATE_TEXT={idle:'空闲',running:'测试中',paused:'已暂停',done:'已完成',error:'异常'};
function esc(s){return String(s==null?'':s).replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));}
function ago(iso){
  if(!iso) return '';
  const d=(Date.now()-new Date(iso).getTime())/1000;
  if(d<60) return Math.floor(d)+' 秒前';
  if(d<3600) return Math.floor(d/60)+' 分钟前';
  if(d<86400) return Math.floor(d/3600)+' 小时前';
  return Math.floor(d/86400)+' 天前';
}
function card(s){
  const st=(s.state||'idle').toLowerCase();
  const pct=Math.round((s.progress||0)*100);
  return '<div class="card">'
    + '<h2><i class="dot '+st+'"></i>'
    + '<a href="/s/'+encodeURIComponent(s.id)+'">'+esc(s.name||s.id)+'</a>'
    + '<span style="margin-left:auto;color:var(--muted);font-size:12px">'+esc(STATE_TEXT[st]||s.state||'')+'</span></h2>'
    + '<div class="kv">'
    + '<span>方案</span><b>'+esc(s.plan||'-')+'</b>'
    + '<span>批次</span><b>'+esc(s.batch||'-')+'</b>'
    + '<span>当前</span><b>'+esc(s.step||'-')+'</b>'
    + '<span>温度/压力</span><b>'+esc((s.temp_point||'-')+' / '+(s.pressure_point||'-'))+'</b>'
    + '</div>'
    + '<div class="bar"><i style="width:'+pct+'%"></i></div>'
    + '<div class="stats">'
    + '<span>进度 <b>'+pct+'%</b></span>'
    + '<span class="ok">合格 <b>'+(s.slot_ok||0)+'</b></span>'
    + '<span class="warn">警告 <b>'+(s.slot_warn||0)+'</b></span>'
    + '<span class="err">异常 <b>'+(s.slot_err||0)+'</b></span>'
    + '<span style="margin-left:auto">'+esc(ago(s.updated_at))+'</span>'
    + '</div></div>';
}
async function tick(){
  try{
    const r=await fetch('/api/stations',{cache:'no-store'});
    const j=await r.json();
    const list=j.stations||[];
    document.getElementById('sub').textContent=
      list.length?('共 '+list.length+' 台设备 · '+new Date().toLocaleTimeString()):'还没有设备上报';
    document.getElementById('grid').innerHTML=
      list.length?list.map(card).join(''):'<div class="empty">还没有设备上报。程序里启用上报并填好地址后，这里会出现。</div>';
  }catch(e){
    document.getElementById('sub').textContent='读取失败：'+e.message;
  }
}
tick(); setInterval(tick,5000);
</script></body></html>`;
}

function detailPage(st, slots, metrics) {
  const rows = slots.map(x => `<tr>
      <td>${esc(x.slot)}</td><td>${esc(x.serial || '-')}</td>
      <td class="${x.state === 'Ok' ? 'ok' : x.state === 'Warn' ? 'warn' : x.state === 'Error' ? 'err' : ''}">${esc(x.state || '-')}</td>
      <td>${esc(x.note || '')}</td></tr>`).join('');

  const mrows = metrics.map(x => `<tr>
      <td>${esc(x.name)}</td><td>${esc(x.value || '-')}</td>
      <td>${esc(x.lim || '-')}</td>
      <td class="${x.result === 'Ok' ? 'ok' : x.result === 'Warn' ? 'warn' : x.result === 'Error' ? 'err' : ''}">${esc(x.result || '-')}</td></tr>`).join('');

  return `<!doctype html><html lang="zh-CN"><head>
<meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>${esc(st.name || st.id)} · M30</title><style>${BASE_CSS}</style></head><body>
<header>
  <a href="/">← 返回</a>
  <h1>${esc(st.name || st.id)}</h1>
  <span class="sub">${esc(st.machine || '')} · 更新于 ${esc(st.updated_at || '')}</span>
</header>
<main>
  <div class="card" style="margin-bottom:12px">
    <div class="kv">
      <span>状态</span><b>${esc(st.state || '-')}</b>
      <span>方案</span><b>${esc(st.plan || '-')}</b>
      <span>型号</span><b>${esc(st.model || '-')}</b>
      <span>批次</span><b>${esc(st.batch || '-')}</b>
      <span>当前步骤</span><b>${esc(st.step || '-')}</b>
      <span>开始时间</span><b>${esc(st.started_at || '-')}</b>
      <span>已运行</span><b>${esc(st.elapsed || '-')}</b>
      <span>温度点/压力点</span><b>${esc((st.temp_point || '-') + ' / ' + (st.pressure_point || '-'))}</b>
      <span>工位统计</span><b>${st.slot_total || 0} 个 · <span class="ok">合格 ${st.slot_ok || 0}</span> · <span class="warn">警告 ${st.slot_warn || 0}</span> · <span class="err">异常 ${st.slot_err || 0}</span></b>
    </div>
  </div>

  <div class="card" style="margin-bottom:12px">
    <h2>工位明细</h2>
    ${slots.length ? `<table><thead><tr><th>工位</th><th>序列号</th><th>状态</th><th>说明</th></tr></thead><tbody>${rows}</tbody></table>`
      : '<div class="empty">这台设备还没上报工位明细</div>'}
  </div>

  <div class="card">
    <h2>指标结果</h2>
    ${metrics.length ? `<table><thead><tr><th>指标</th><th>数值</th><th>限值</th><th>结果</th></tr></thead><tbody>${mrows}</tbody></table>`
      : '<div class="empty">这台设备还没上报指标</div>'}
  </div>
</main></body></html>`;
}

function simplePage(title, body) {
  return `<!doctype html><html lang="zh-CN"><head><meta charset="utf-8">
<title>${esc(title)}</title><style>${BASE_CSS}</style></head>
<body><header><a href="/">← 返回</a><h1>${esc(title)}</h1></header>
<main><div class="empty">${esc(body)}</div></main></body></html>`;
}

// ─── 小工具 ──────────────────────────────────────────────────────────────────

function json(obj, status = 200) {
  return new Response(JSON.stringify(obj), {
    status,
    headers: { 'content-type': 'application/json; charset=utf-8', 'cache-control': 'no-store' },
  });
}

function html(body) {
  return new Response(body, {
    headers: { 'content-type': 'text/html; charset=utf-8', 'cache-control': 'no-store' },
  });
}

function esc(s) {
  return String(s == null ? '' : s).replace(/[&<>"']/g, c => (
    { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]
  ));
}
