// 通用小工具:建 DOM、格式化、提示框、请求
export function h(tag, attrs = {}, ...children) {
  const svg = ['svg', 'rect', 'line', 'polyline', 'text', 'path', 'g', 'title'].includes(tag);
  const el = svg ? document.createElementNS('http://www.w3.org/2000/svg', tag) : document.createElement(tag);
  for (const [k, v] of Object.entries(attrs || {})) {
    if (v === null || v === undefined || v === false) continue;
    if (k.startsWith('on')) el.addEventListener(k.slice(2), v);
    else if (k === 'class') el.setAttribute('class', v);
    else if (k === 'style') el.setAttribute('style', v);
    else if (k === 'value') el.value = v;
    else el.setAttribute(k, v === true ? '' : v);
  }
  for (const c of children.flat(Infinity)) {
    if (c === null || c === undefined || c === false) continue;
    el.append(c.nodeType ? c : document.createTextNode(String(c)));
  }
  return el;
}

export * from './format.js';

export function tip(el, text) {
  const box = document.getElementById('tip');
  const show = (x, y) => {
    box.textContent = typeof text === 'function' ? text() : text;
    box.hidden = false;
    const r = box.getBoundingClientRect();
    box.style.left = Math.min(x + 12, innerWidth - r.width - 8) + 'px';
    box.style.top = Math.max(8, y - r.height - 10) + 'px';
  };
  el.addEventListener('pointermove', (e) => show(e.clientX, e.clientY));
  el.addEventListener('pointerleave', () => { box.hidden = true; });
  el.addEventListener('focus', () => { const r = el.getBoundingClientRect(); show(r.left, r.top + 20); });
  el.addEventListener('blur', () => { box.hidden = true; });
  return el;
}

let toastTimer;
export function toast(message) {
  const box = document.getElementById('toast');
  box.textContent = message;
  box.hidden = false;
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => { box.hidden = true; }, 4000);
}

export async function api(path, { method = 'GET', body } = {}) {
  const res = await fetch(path, {
    method,
    headers: method === 'GET' ? {} : { 'Content-Type': 'application/json', 'X-AIQ': '1' },
    body: body ? JSON.stringify(body) : undefined,
  });
  const json = await res.json();
  if (!res.ok) throw new Error(json.error || res.statusText);
  return json;
}

// 颜色跟着各家走,和额度卡片一致。图里按这个顺序叠:相邻两种颜色,色觉不同的人也分得开
export const SOURCES = {
  claude: { name: 'Claude', color: 'var(--s2)' },
  antigravity: { name: 'Antigravity', color: 'var(--s7)' },
  codex: { name: 'Codex', color: 'var(--s6)' },
  dsh: { name: 'DeepSeek dsh', color: 'var(--s1)' },
  workbuddy: { name: 'WorkBuddy', color: 'var(--s5)' },
  gemini: { name: 'Gemini CLI', color: 'color-mix(in srgb, var(--s7) 60%, var(--surface))' }, // 和 Antigravity 同是紫色,浅一档
  proxy: { name: '本地代理', color: 'var(--s4)' },
  zcode: { name: 'ZCode', color: 'var(--s8)' },
  minimax: { name: 'MiniMax', color: 'var(--ink2)' }, // 颜色只备了八种,第九个用中性色
};

/** 每秒 token 数 */
export const rate = (v) => (v < 10 ? v.toFixed(1) : Math.round(v).toLocaleString());

/** 每天输出速度的小折线,下沿是 0。没用的那天跳过,只有一天就画不成线 */
export function spark(daily, width = 64) {
  if (daily.length < 2) return h('span', {});
  const max = Math.max(...daily.map((d) => d.rate));
  const first = Date.parse(daily[0].day);
  const span = Date.parse(daily.at(-1).day) - first;
  const points = daily.map((d) => `${(((Date.parse(d.day) - first) / span) * (width - 2) + 1).toFixed(1)},${(15 - (d.rate / max) * 13).toFixed(1)}`).join(' ');
  return h('svg', { class: 'spark', viewBox: `0 0 ${width} 16`, width, height: 16, role: 'img', 'aria-label': `每天的输出速度:${daily.map((d) => `${d.day.slice(5)} ${rate(d.rate)}`).join(',')}` },
    h('title', {}, daily.map((d) => `${d.day.slice(5)}  ${rate(d.rate)} token/秒`).join('\n')), h('polyline', { points }));
}
