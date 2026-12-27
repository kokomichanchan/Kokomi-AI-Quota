// 消耗统计页
import { h, tokens, usd, tip, api, rate, spark, SOURCES } from './ui.js';

// 上次选的范围和指标记在浏览器里
const view = { days: 30, source: '', machine: '', cache: true, metric: 'cost', allModels: false };
try { Object.assign(view, JSON.parse(localStorage.getItem('aiq.stats')) || {}); } catch {}
const remember = () => localStorage.setItem('aiq.stats', JSON.stringify(view));

const METRICS = {
  cost: { title: '每日花费(按 API 价折算)', day: (d, k) => d.sourcesCost[k], row: (m) => m.cost, show: usd },
  tokens: { title: '每日 token', day: (d, k) => (view.cache ? d.sources : d.sourcesNoCache)[k], row: (m) => m.total, show: tokens },
  requests: { title: '每日请求数', day: (d, k) => d.sourcesRequests[k], row: (m) => m.requests, show: (v) => Math.round(v).toLocaleString() },
};

function niceMax(v) {
  if (v <= 0) return 1;
  const base = 10 ** Math.floor(Math.log10(v));
  return [1, 2, 4, 5, 8, 10].map((m) => m * base).find((m) => m >= v);
}

// 每日堆叠柱状图
function dailyChart(daily, keys, width) {
  const height = 240;
  const left = 56;
  const bottom = 20;
  const top = 8;
  const metric = METRICS[view.metric];
  const value = (d, k) => metric.day(d, k) || 0;
  const max = niceMax(Math.max(0, ...daily.map((d) => keys.reduce((s, k) => s + value(d, k), 0))));
  const plotW = width - left;
  const plotH = height - top - bottom;
  const band = plotW / Math.max(1, daily.length);
  const bar = Math.max(1, Math.min(24, band - 2));
  const y = (v) => top + plotH - (v / max) * plotH;
  const svg = h('svg', { class: 'chart', viewBox: `0 0 ${width} ${height}`, height, role: 'img', 'aria-label': metric.title });
  for (let i = 0; i <= 4; i++) {
    const v = (max / 4) * i;
    svg.append(h('line', { class: i ? 'grid' : 'axis', x1: left, x2: width, y1: y(v), y2: y(v) }),
      h('text', { x: left - 6, y: y(v) + 4, 'text-anchor': 'end' }, view.metric === 'cost' ? `$${v >= 10 ? Math.round(v).toLocaleString() : v.toFixed(2)}` : metric.show(v)));
  }
  const every = Math.ceil(daily.length / Math.max(2, Math.floor(plotW / 56)));
  daily.forEach((d, i) => {
    const x = left + i * band + (band - bar) / 2;
    let base = 0;
    const present = keys.filter((k) => value(d, k) > 0);
    present.forEach((k, n) => {
      const y1 = y(base + value(d, k));
      const y0 = y(base) - (n ? 2 : 0); // 堆叠段之间留 2px 缝
      const hgt = Math.max(0.5, y0 - y1);
      const r = n === present.length - 1 ? Math.min(4, bar / 2, hgt) : 0;
      svg.append(h('path', {
        d: `M${x},${y0}V${y1 + r}Q${x},${y1} ${x + r},${y1}H${x + bar - r}Q${x + bar},${y1} ${x + bar},${y1 + r}V${y0}Z`,
        style: `fill:${SOURCES[k]?.color}`,
      }));
      base += value(d, k);
    });
    if ((daily.length - 1 - i) % every === 0) {
      svg.append(h('text', { x: x + bar / 2, y: height - 4, 'text-anchor': 'middle' }, d.day.slice(5).replace('-', '/')));
    }
    const label = [d.day, ...present.map((k) => `${SOURCES[k]?.name || k}  ${metric.show(value(d, k))}`),
      `合计  ${metric.show(base)}`, view.metric === 'cost' ? `${tokens(d.total)} token` : `折算  ${usd(d.cost)}`].join('\n');
    svg.append(tip(h('rect', { class: 'hit', x: left + i * band, y: top, width: band, height: plotH, tabindex: 0, 'aria-label': label.replace(/\n/g, ',') }), label));
  });
  return svg;
}

function table(head, rows) {
  return h('div', { class: 'table-wrap' }, h('table', {},
    h('thead', {}, h('tr', {}, head.map((t) => h('th', {}, t)))),
    h('tbody', {}, rows.map((r) => h('tr', {}, r.map((c) => h('td', {}, c)))))));
}

function heatmap(heat) {
  const max = Math.max(1, ...heat.flat());
  const names = ['周日', '周一', '周二', '周三', '周四', '周五', '周六'];
  const grid = h('div', { class: 'heat' }, h('div'), [...Array(24)].map((_, i) => h('div', { class: 'hr' }, i % 3 ? '' : i)));
  for (const wd of [1, 2, 3, 4, 5, 6, 0]) {
    grid.append(h('div', {}, names[wd]));
    heat[wd].forEach((v, hr) => {
      const step = v ? Math.max(1, Math.ceil(Math.sqrt(v / max) * 6)) : 0;
      grid.append(tip(h('div', { class: 'cell', style: `background:var(--h${step})` }), `${names[wd]} ${hr}:00–${hr + 1}:00\n${tokens(v)} token(不含缓存读取)`));
    });
  }
  return grid;
}

// 四种 token 各占多少:数量和花钱的比例常常差很远
const PARTS = [
  { name: '缓存读取', count: 'cacheRead', cost: 'costCacheRead', color: 'var(--h2)' },
  { name: '普通输入', count: 'input', cost: 'costInput', color: 'var(--h4)' },
  { name: '缓存写入', count: 'cacheWrite', cost: 'costCacheWrite', color: 'var(--h5)' },
  { name: '输出', count: 'output', cost: 'costOutput', color: 'var(--h6)' },
];

function composition(label, t, key, show) {
  const total = PARTS.reduce((s, p) => s + t[p[key]], 0) || 1;
  const percent = (p) => (t[p[key]] / total) * 100;
  const pct = (p) => (percent(p) > 0 && percent(p) < 1 ? '<1%' : `${Math.round(percent(p))}%`);
  return h('div', { class: 'share' },
    h('span', { class: 'muted' }, label),
    h('div', { class: 'share-bar' }, PARTS.filter((p) => t[p[key]] > 0).map((p) =>
      tip(h('i', { style: `flex-grow:${percent(p)};background:${p.color}`, tabindex: 0 }), `${p.name}\n${show(t[p[key]])} · ${pct(p)}`))),
    h('div', { class: 'legend' }, PARTS.map((p) => h('span', {}, h('i', { style: `background:${p.color}` }), `${p.name} ${pct(p)}`))));
}

// OpenAI 按账号记的数,和本机统计是两套口径,只单独列出、不并进任何合计
function officialPanels(accounts) {
  return accounts.filter((a) => a.enabled && a.official?.daily.length).map((a) => {
    const { daily, total } = a.official;
    const max = Math.max(1, ...daily.map((d) => d.tokens));
    const row = (d) => h('div', { class: 'hbar' },
      h('span', {}, d.day),
      h('div', { class: 'track' }, tip(h('i', { style: `width:${(d.tokens / max) * 100}%;background:${SOURCES.codex.color}` }), `${d.day}\n${d.tokens.toLocaleString()} token`)),
      h('span', { class: 'num' }, tokens(d.tokens)));
    return h('details', { class: 'panel' },
      h('summary', {}, `官方按天数 · ${a.label}${a.email ? `(${a.email})` : ''}`),
      h('p', { class: 'muted' }, `OpenAI 按账号记录的 token,别的设备上用的也算。和本页其他数字分开,不相加,也不随上面的时间范围变。${total == null ? '' : `账号累计 ${tokens(total)}。`}`),
      daily.slice(0, 30).map(row),
      daily.length > 30 && h('details', {}, h('summary', {}, `更早的 ${daily.length - 30} 天`), daily.slice(30).map(row)));
  });
}

export async function renderStats(root, state) {
  remember();
  const data = await api(`/api/stats?days=${view.days}&source=${view.source}&machine=${encodeURIComponent(view.machine)}`);
  // 记住的来源或电脑已经没有数据了,就退回“全部”
  if ((view.source && !data.sources.includes(view.source)) || (view.machine && view.machine !== 'local' && !data.machines.includes(view.machine))) {
    view.source = '';
    view.machine = '';
    return renderStats(root, state);
  }
  const rerender = () => renderStats(root, state);
  const metric = METRICS[view.metric] || METRICS[(view.metric = 'cost')];
  const seg = h('div', { class: 'seg' }, [[1, '今天'], [7, '7 天'], [30, '30 天'], [90, '90 天'], [0, '全部']].map(([d, t]) =>
    h('button', { class: view.days === d ? 'on' : '', 'aria-pressed': String(view.days === d), onclick: () => { view.days = d; rerender(); } }, t)));
  const select = h('select', { onchange: (e) => { view.source = e.target.value; rerender(); }, 'aria-label': '来源' },
    h('option', { value: '' }, '全部来源'), data.sources.map((s) => h('option', { value: s }, SOURCES[s]?.name || s)));
  select.value = view.source;
  const machines = data.machines.length ? h('select', { onchange: (e) => { view.machine = e.target.value; rerender(); }, 'aria-label': '电脑' },
    h('option', { value: '' }, '全部电脑'), h('option', { value: 'local' }, '本机'), data.machines.map((m) => h('option', { value: m }, m))) : null;
  if (machines) machines.value = view.machine;
  const cacheToggle = view.metric === 'tokens' && h('label', {}, h('input', { type: 'checkbox', checked: view.cache, onchange: (e) => { view.cache = e.target.checked; rerender(); } }), ' 图里包含缓存读取');

  const t = data.totals;
  const hitRate = (x) => { const prompt = x.input + x.cacheWrite + x.cacheRead; return prompt ? `${Math.round((x.cacheRead / prompt) * 100)}%` : '—'; };
  const body = (label, value, hint) => [h('div', { class: 'label' }, label), h('div', { class: 'value' }, value), h('div', { class: 'muted' }, hint)];
  // 前三张卡同时是图表的指标开关
  const pick = (key, label, value, hint) => h('button', {
    class: `tile pick-tile ${view.metric === key ? 'on' : ''}`, 'aria-pressed': String(view.metric === key), title: '点击让下面的图按它画',
    onclick: () => { view.metric = key; rerender(); },
  }, body(label, value, hint));
  const tiles = h('div', { class: 'tiles full' },
    pick('cost', '按 API 价折算', usd(t.cost), t.unpriced ? `另有 ${tokens(t.unpriced)} token 没有价格` : '订阅用户不按此扣费'),
    pick('tokens', '总 token', tokens(t.total), `输入 ${tokens(t.input + t.cacheWrite + t.cacheRead)} · 输出 ${tokens(t.output)}`),
    pick('requests', '请求数', t.requests.toLocaleString(), `${t.sessions.toLocaleString()} 个会话`),
    h('div', { class: 'tile' }, body('缓存命中率', hitRate(t), `缓存替你省了约 ${usd(Math.max(0, t.saved))}`)));

  const keys = Object.keys(SOURCES).filter((k) => data.bySource.some((s) => s.source === k));
  const chartBox = h('div');
  const panel = (title, ...content) => h('section', { class: 'panel' }, h('h2', {}, title), content);
  const wide = (el) => { if (el) el.classList.add('full'); return el; };
  const daily = h('section', { class: 'panel full' },
    h('div', { class: 'panel-head' }, h('h2', {}, metric.title),
      keys.length > 1 && h('div', { class: 'legend' }, keys.map((k) => h('span', {}, h('i', { style: `background:${SOURCES[k].color}` }), SOURCES[k].name)))),
    chartBox,
    h('details', {}, h('summary', {}, '看表格'), table(['日期', '请求', '输入', '缓存写入', '缓存读取', '输出', '合计', '折算'],
      [...data.daily].reverse().filter((d) => d.total).map((d) => [d.day, d.requests, tokens(d.input), tokens(d.cacheWrite), tokens(d.cacheRead), tokens(d.output), tokens(d.total), usd(d.cost)]))));

  // 按当前指标排序,名字下面画占比
  const ranked = [...data.byModel].sort((a, b) => metric.row(b) - metric.row(a));
  const peak = Math.max(1e-9, ...ranked.map(metric.row));
  const nameCell = (m) => [m.model, h('div', { class: 'mini-bar' }, h('i', { style: `width:${(metric.row(m) / peak) * 100}%;background:${SOURCES[m.source]?.color}` }))];
  const models = panel('按模型', table(['模型', '来源', '请求', '输入', '缓存写入', '缓存读取', '命中率', '输出', '合计', '折算', '缓存省下'],
    ranked.slice(0, view.allModels ? ranked.length : 10).map((m) => [nameCell(m), SOURCES[m.source]?.name || m.source, m.requests.toLocaleString(), tokens(m.input), tokens(m.cacheWrite),
      tokens(m.cacheRead), hitRate(m), tokens(m.output), tokens(m.total), m.unpriced ? '—' : usd(m.cost), m.unpriced ? '—' : usd(Math.max(0, m.saved))])),
    ranked.length > 10 && h('button', { class: 'btn small more', onclick: () => { view.allModels = !view.allModels; rerender(); } },
      view.allModels ? '只看前 10 个' : `显示全部 ${ranked.length} 个模型`));

  const split = (name, x) => [name, usd(x.costCacheRead), usd(x.costInput), usd(x.costCacheWrite), usd(x.costOutput), usd(x.cost)];
  const money = panel('钱花在哪',
    composition('token 占比', t, 'count', tokens),
    t.cost > 0 && composition('花费占比', t, 'cost', usd),
    h('details', {}, h('summary', {}, '按模型看四项金额'),
      table(['模型', '缓存内:读取', '缓存外:普通输入', '缓存外:写缓存', '输出', '合计'],
        [split('全部', t), ...data.byModel.filter((m) => !m.unpriced).sort((a, b) => b.cost - a.cost).map((m) => split(m.model, m))]),
      h('p', { class: 'muted' }, '缓存内是命中缓存的那部分提示词,缓存外是没命中的(按普通输入价,或按写缓存价)。Claude Code 几乎把没命中的内容都写进缓存,所以它的缓存外主要在「写缓存」一列;Codex 的记录里写缓存都是 0,全算在「普通输入」。没有价格的模型不在表里。')));

  const maxProject = Math.max(1, ...data.byProject.map((p) => p.total));
  if (state.settings.maskEmail) data.byProject.forEach((p, i) => { p.project = `项目 ${i + 1}`; }); // 截图用
  const projects = panel('按项目(前 15)', data.byProject.map((p) => h('div', { class: 'hbar' },
    h('span', { title: p.project }, p.project),
    h('div', { class: 'track' }, tip(h('i', { style: `width:${(p.total / maxProject) * 100}%` }), `${p.project}\n${tokens(p.total)} token\n${p.requests.toLocaleString()} 次请求`)),
    h('span', { class: 'num' }, `${tokens(p.total)} · ${usd(p.cost)}`))));

  const secs = (v) => (v === null ? '—' : v < 10000 ? `${(v / 1000).toFixed(1)} 秒` : `${Math.round(v / 1000)} 秒`);
  const both = (usual, slow, show) => (usual == null ? '—' : [show(usual), slow != null && h('small', { class: 'muted' }, ` 慢时 ${show(slow)}`)]);
  const speed = data.speed.length && panel('响应速度(按模型)',
    table(['模型', '来源', '输出速度(token/秒)', '每天走势', '首字延迟', '整次耗时', '样本'],
      data.speed.map((s) => [s.model, SOURCES[s.source]?.name || s.source, both(s.rate, s.slow, rate), spark(s.daily, 90), both(s.ttft, s.ttftSlow, secs), both(s.ms, s.msSlow, secs), (s.samples || s.ttftSamples).toLocaleString()])),
    h('p', { class: 'muted' }, '每个模型分开算:前面是平时(中位数),「慢时」是最慢的那一成;不到十次的不写慢时。走势是每天的输出速度,往下走就是变慢了。'),
    h('p', { class: 'muted' }, '整次耗时从发出请求算到回复收完;输出速度 = 输出 token ÷ 整次耗时,含排队、思考和首字等待,所以比模型实际吐字慢,适合和自己以前比,不适合跨工具比。首字延迟只有 Codex、dsh 和走本地代理的请求记了;Codex 是按轮记的(每轮第一个请求),和整次耗时不是同一批样本,两列不能相减。'));

  document.getElementById('tip').hidden = true;
  root.replaceChildren(h('div', { class: 'board' }, [
    h('div', { class: 'filters full' }, seg, select, machines, cacheToggle,
      h('span', { class: 'grow' }),
      h('a', { class: 'btn', href: '/api/export.csv' }, '导出 CSV'),
      h('button', { class: 'btn', onclick: async () => { await api('/api/scan', { method: 'POST' }); setTimeout(rerender, 3000); } }, '重新扫描')),
    state.scan.running && h('div', { class: 'notice full' }, `正在扫描本机记录 ${state.scan.done}/${state.scan.total || '?'},数字还会增加`),
    tiles, daily,
    data.byModel.length ? money : h('div', { class: 'empty' }, '这段时间没有本地记录'),
    panel('什么时候用得最多', heatmap(data.heat)),
    data.byModel.length > 0 && wide(models),
    data.byProject.length > 0 && (speed ? projects : wide(projects)),
    speed && (data.byProject.length ? speed : wide(speed)),
    ...(view.source === '' || view.source === 'codex' ? officialPanels(state.accounts).map(wide) : []),
    h('p', { class: 'muted full' }, '统计来自本机各工具写下的会话记录,只读取 token 数字。网页版、手机端的消耗不包含在内;其他电脑的要在设置里配同步文件夹。'),
    h('p', { class: 'muted full' }, `折算价:用 LiteLLM 公开价目表${data.priceTableAt ? `(${new Date(data.priceTableAt).toLocaleDateString()} 更新)` : '(还没下载到)'},表里没有时 Claude 用内置的官方价;设置页改过的单价优先。`),
  ].filter(Boolean)));
  let drawn = 0; // 图按格子的宽度画,窗口变宽变窄就重画
  const draw = () => { const w = Math.max(320, chartBox.clientWidth || 1000); if (w !== drawn) { drawn = w; chartBox.replaceChildren(dailyChart(data.daily, keys, w)); } };
  draw();
  new ResizeObserver(draw).observe(chartBox);
}
