// 悬浮窗的皮肤:每种只是一组参数,怎么画在 widget.ps1 里。加一种新样式就在 SKINS 里加一段。
// 颜色写成 #RRGGBB 或 #AARRGGBB(前两位是不透明度)。
const DARK = { card: '#1D1F24', line: '#2EFFFFFF', ink: '#efefef', ink2: '#9c9c9c', track: '#24FFFFFF', ok: '#4a9bf0', warn: '#fbb315', crit: '#f25a5c', hover: '#12FFFFFF' };
const LIGHT = { card: '#FFFFFF', line: '#24000000', ink: '#191919', ink2: '#666666', track: '#18000000', ok: '#257de0', warn: '#b97d00', crit: '#d62f30', hover: '#0D000000' };
const LOOK = {
  fill: null, // 底色渐变 [颜色, 颜色…];不写就用 card。card 同时是菜单和提示框的底色,要不透明
  angle: 90, // 渐变方向
  edge: null, // 边框渐变;不写就用 line
  edgeWidth: 1,
  radius: 14, // 圆角
  chip: 4, // 档位小框的圆角
  bar: null, // 额度条的圆角;不写就是两头全圆
  shadow: { color: '#000000', blur: 12, depth: 2, direction: 270, opacity: 0.3 },
  glow: null, // 第二层阴影或外发光
  sheen: null, // 盖在底色上的高光渐变
  lens: 0, // 边缘内侧那圈柔光,0–1
  scan: '', // 扫描线颜色
  blur: 0, // 背后虚化:3 轻、4 重
  wallpaper: false, // 用桌面壁纸的颜色打底
  halo: '', // 字的描边光,背景太花时才看得清
  font: '',
  aliased: false, // 字的边缘不做平滑
  tight: false, // 等宽字体太占地方:去掉数字和汉字之间的空格
};
const dark = (o) => ({ ...LOOK, ...DARK, ...o });
const light = (o) => ({ ...LOOK, ...LIGHT, ...o });
const both = (d, l = {}) => ({ dark: dark(d), light: light(l) });
const one = (tokens) => ({ dark: tokens, light: tokens }); // 样子固定,不跟深浅色变

export const SKINS = [
  { id: 'solid', name: '纯色', ...both({}) },
  { id: 'frost', name: '毛玻璃', ...both(
    { fill: ['#A61B1D22'], edge: ['#66FFFFFF', '#1FFFFFFF'], ink: '#f7f7f7', ink2: '#c6c9cf', track: '#38FFFFFF', shadow: null, blur: 4 },
    { fill: ['#A6FFFFFF'], edge: ['#CCFFFFFF', '#33FFFFFF'], ink2: '#4c4f55', track: '#26000000', shadow: null, blur: 4 }) },
  { id: 'liquid', name: '液态玻璃', ...both(
    { fill: ['#6612151B', '#4D12151B', '#7312151B'], edge: ['#F2FFFFFF', '#59FFFFFF', '#1FFFFFFF', '#40FFFFFF', '#CCFFFFFF'], angle: 60, edgeWidth: 1.5, radius: 24, chip: 7, ink: '#ffffff', ink2: '#d5d9e0', track: '#40FFFFFF', shadow: null, sheen: ['#4DFFFFFF', '#0FFFFFFF', '#00FFFFFF', '#00FFFFFF', '#1FFFFFFF'], lens: 0.55, blur: 3, halo: '#66000000' },
    { fill: ['#80FFFFFF', '#59FFFFFF', '#8CFFFFFF'], edge: ['#FFFFFFFF', '#99FFFFFF', '#40FFFFFF', '#80FFFFFF', '#FFFFFFFF'], angle: 60, edgeWidth: 1.5, radius: 24, chip: 7, ink: '#101114', ink2: '#3f434b', track: '#2B000000', shadow: null, sheen: ['#99FFFFFF', '#26FFFFFF', '#00FFFFFF', '#00FFFFFF', '#40FFFFFF'], lens: 0.8, blur: 3, halo: '#80FFFFFF' }) },
  { id: 'clear', name: '透明', ...both(
    { fill: ['#80101216'], line: '#33FFFFFF', ink: '#ffffff', ink2: '#dcdfe4', track: '#4DFFFFFF', shadow: null, halo: '#E6000000' },
    { fill: ['#99FFFFFF'], line: '#33000000', ink: '#0d0e10', ink2: '#2f3238', track: '#40000000', shadow: null, halo: '#F2FFFFFF' }) },
  { id: 'mica', name: '云母', ...both(
    { fill: ['#C71C1E24'], line: '#26FFFFFF', ink2: '#b3b6bd', radius: 9, wallpaper: true },
    { fill: ['#C7F6F6F8'], line: '#1F000000', ink2: '#55585e', radius: 9, wallpaper: true }) },
  { id: 'oled', name: '纯黑', ...one(dark({ card: '#000000', line: '#3DFFFFFF', ink: '#ffffff', ink2: '#949494', track: '#2EFFFFFF', shadow: null })) },
  { id: 'aurora', name: '极光', ...both(
    { card: '#1B2348', fill: ['#1D2F6B', '#46307F', '#155F68', '#152845'], angle: 55, edge: ['#99A78BFA', '#4D5EEAD4', '#997DD3FC'], ink: '#ffffff', ink2: '#c9d1ec', track: '#33FFFFFF', ok: '#7cd4ff', warn: '#ffc94d', crit: '#ff8088' },
    { card: '#F3F1FF', fill: ['#D8E6FF', '#EADCFF', '#CFF3EC', '#FCE3F1'], angle: 55, edge: ['#998B7BEA', '#6638BDB0', '#99589BE8'], ink: '#1d1b33', ink2: '#55536f', ok: '#4a63e0', warn: '#a35f00', crit: '#c92a45' }) },
  { id: 'neon', name: '霓虹', ...one(dark({ card: '#0B0A1A', edge: ['#FF2BD6', '#7A5CFF', '#00E5FF'], angle: 60, edgeWidth: 1.5, ink: '#eaf7ff', ink2: '#a59fd2', track: '#3D7A5CFF', ok: '#00e5ff', warn: '#ffc02e', crit: '#ff4d6d', hover: '#1FFF2BD6', shadow: { color: '#FF2BD6', blur: 14, depth: 1, direction: 180, opacity: 0.75 }, glow: { color: '#00E5FF', blur: 14, depth: 1, direction: 0, opacity: 0.75 } })) },
  { id: 'soft', name: '新拟态', ...both(
    { card: '#2B2E35', line: '#0AFFFFFF', ink: '#eceef2', ink2: '#a2a7b1', track: '#40000000', radius: 18, shadow: { color: '#0E0F12', blur: 11, depth: 4, direction: 315, opacity: 0.85 }, glow: { color: '#4A505B', blur: 11, depth: 3, direction: 135, opacity: 0.75 } },
    { card: '#E6EAF0', line: '#66FFFFFF', ink: '#2b3040', ink2: '#5d6577', track: '#26405070', radius: 18, shadow: { color: '#8E9AB0', blur: 11, depth: 4, direction: 315, opacity: 0.75 }, glow: { color: '#FFFFFF', blur: 11, depth: 3, direction: 135, opacity: 1 } }) },
  { id: 'clay', name: '黏土', ...one(light({ card: '#FBEFF6', fill: ['#FFE1EB', '#E6DCFF'], angle: 60, line: '#FFFFFF', edgeWidth: 2, radius: 22, chip: 7, ink: '#43344f', ink2: '#75658a', track: '#2B6B4A8A', ok: '#7f6bf2', warn: '#b86000', crit: '#cf3352', sheen: ['#80FFFFFF', '#00FFFFFF', '#00FFFFFF'], shadow: { color: '#8E6FB0', blur: 12, depth: 3, direction: 270, opacity: 0.5 } })) },
  { id: 'brutal', name: '新粗野', ...one(light({ card: '#FFE45C', line: '#111111', edgeWidth: 2.5, radius: 0, chip: 0, bar: 0, ink: '#111111', ink2: '#574d14', track: '#33000000', ok: '#2450f0', warn: '#b04400', crit: '#cc0028', hover: '#1F000000', shadow: { color: '#111111', blur: 0, depth: 5, direction: 315, opacity: 1 } })) },
  { id: 'pixel', name: '像素', ...one(dark({ card: '#1A1C3A', line: '#F4F4F4', edgeWidth: 3, radius: 0, chip: 0, bar: 0, ink: '#f4f4f4', ink2: '#a3aede', track: '#40467F', ok: '#41d3f2', warn: '#ffcd42', crit: '#ff5c74', hover: '#26FFFFFF', shadow: { color: '#000000', blur: 0, depth: 4, direction: 315, opacity: 0.8 }, font: 'Consolas, SimSun', aliased: true, tight: true })) },
  { id: 'terminal', name: '终端', ...one(dark({ card: '#07130B', line: '#6639E07F', radius: 4, chip: 0, bar: 0, ink: '#8dffba', ink2: '#4fb37b', track: '#2939E07F', ok: '#39e07f', warn: '#ffcc4d', crit: '#ff6b5e', hover: '#1F39E07F', scan: '#33000000', glow: { color: '#39E07F', blur: 12, depth: 0, direction: 0, opacity: 0.35 }, font: 'Consolas, Microsoft YaHei UI', tight: true })) },
  { id: 'paper', name: '报纸', ...one(light({ card: '#F6EFDF', fill: ['#F8F2E4', '#EEE3CB'], line: '#802B2419', radius: 2, chip: 1, bar: 0, ink: '#2b2419', ink2: '#675b45', track: '#262B2419', ok: '#3c5a78', warn: '#935600', crit: '#a32d28', font: 'Georgia, SimSun' })) },
];

const skinOf = (id) => SKINS.find((s) => s.id === id) || SKINS[0];

const alphaOf = (c) => (c.length === 9 ? parseInt(c.slice(1, 3), 16) / 255 : 1);
const withAlpha = (c, alpha) => `#${Math.round(alpha * 255).toString(16).padStart(2, '0').toUpperCase()}${c.slice(-6)}`;
const mix = (a, b, share) => `#${[1, 3, 5].map((i) => Math.round(parseInt(a.slice(i, i + 2), 16) * (1 - share) + parseInt(b.slice(i, i + 2), 16) * share).toString(16).padStart(2, '0')).join('')}`;
const average = (list) => list.reduce((a, b) => a + b, 0) / list.length;
const fillOf = (t) => t.fill || [t.card];
/** 这种样式自带的底色透明度,百分数 */
const ownClear = (t) => Math.round((1 - average(fillOf(t).map(alphaOf))) * 100);

/** 把底色调成指定的透明度。只动底色,字、额度条、边框都不变淡 */
function tune(t, clear) {
  const own = ownClear(t);
  const want = clear ?? own;
  if (want === own) return { ...t, seeThrough: own > 0 };
  const alphas = fillOf(t).map(alphaOf);
  const scale = (1 - want / 100) / (average(alphas) || 1); // 渐变里各段深浅的比例保持不变
  return {
    ...t,
    fill: fillOf(t).map((c, i) => withAlpha(c, Math.min(1, alphas[i] * scale))),
    seeThrough: want > 0,
    ink2: want >= 30 && !t.blur ? mix(t.ink2, t.ink, 0.5) : t.ink2, // 小灰字也要跟上
    halo: t.halo || (want >= 30 && !t.blur ? withAlpha(t.card, 0.85) : ''), // 背后看得清了,字就要描一圈底色
  };
}

/** 一种样式的最终参数。clear 是用户给每种样式单独调的底色透明度 { 样式: 百分数 } */
export function skinFor(id, clear = {}) {
  const s = skinOf(id);
  return { id: s.id, name: s.name, clear: clear[s.id] ?? ownClear(s.dark), tuned: s.id in clear, dark: tune(s.dark, clear[s.id]), light: tune(s.light, clear[s.id]) };
}

// 各家的标准色:悬浮窗圆点、倍率底色,以及额度条的“各家标准色”预设
export const BRAND = { claude: '#f47230', codex: '#0aac23', antigravity: '#9887ef', gemini: '#9887ef', deepseek: '#338ced', novelai: '#d6c97f' };
