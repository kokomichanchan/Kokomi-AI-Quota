// 「帮助」页:怎么用、常见问题、关于(版本、更新、反馈、许可)。还有第一次启动时的“找到了什么”
import { h, api, toast, tokens, clock, SOURCES } from './ui.js';

const QQ = '3790172438';
const HOMES = [['GitHub', 'https://github.com/kokomichanchan/Kokomi-AI-Quota'], ['Gitee(国内)', 'https://gitee.com/kokomichan/Kokomi-AI-Quota']];
const day = (at) => { const d = new Date(at); return `${d.getMonth() + 1} 月 ${d.getDate()} 日 ${clock(at)}`; };
const act = (fn) => async () => { try { await fn(); } catch (e) { toast(e.message); } };
const link = (text, href) => h('a', { href, target: '_blank', rel: 'noopener' }, text);

export const launchText = (state) => (state.installed ? '从开始菜单或桌面打开「扣扣米AI额度表」' : '双击「启动.cmd」');

async function copy(text) {
  try { await navigator.clipboard.writeText(text); toast('已复制'); } catch { toast(`没能复制,号码是 ${text}`); }
}

// ---------- 关于 ----------
function updateLine(u, reload) {
  const post = (action) => act(async () => { await api('/api/update', { method: 'POST', body: { action } }); await reload(); });
  const button = (text, action, kind = '') => h('button', { class: `btn small ${kind}`, disabled: !!u.busy, onclick: post(action) }, text);
  const page = (text) => h('a', { class: 'btn small', href: u.latest?.page || u.page, target: '_blank', rel: 'noopener' }, text);
  if (u.busy === 'check') return ['正在查…'];
  if (u.busy === 'download') return ['正在后台下载新版…'];
  if (u.busy === 'swap') return ['正在换上新版…'];
  if (u.latest) {
    const name = `有新版 ${u.latest.version}`;
    if (!u.installed) return [`${name},源码版要自己下载`, page('去下载')];
    if (u.manual) return [`${name},这次要重新下载安装包,账号和记录都会留着`, page('去下载')];
    if (u.failed) return [`${name}换上去没跑起来,已退回 ${u.version}(${u.failed.reason})`, button('再试一次', 'install'), page('手动下载')];
    if (u.mode === 'silent') return [u.ready ? `${name}已经下载好,没人用的时候会自己换上` : name, button('现在就换', 'install')];
    return [name, button('现在更新', 'install', 'primary')];
  }
  if (u.error) return [u.error, button('再查一次', 'check')];
  return [u.checkedAt ? `已经是最新版,${day(u.checkedAt)} 查过` : '还没查过新版', button('检查更新', 'check')];
}

function about(state, save, reload) {
  const u = state.update;
  const [status, ...buttons] = updateLine(u, reload);
  const row = (name, hint, ...control) => h('div', { class: 'opt' }, h('div', {}, name, hint && h('small', {}, hint)), h('div', { class: 'about-act' }, control));
  const modes = [['silent', '自动换上'], ['ask', '只提醒'], ['off', '不查']];
  return h('section', { class: 'panel', id: 'about' }, h('h2', {}, '关于'),
    h('div', { class: 'about-head' }, h('img', { src: 'icon.png', alt: '' }), h('div', {}, h('b', {}, '扣扣米 AI 额度表'), h('div', { class: 'muted' }, `版本 ${u.version}${u.updatedAt ? ` · ${day(u.updatedAt)} 更新` : ''}`))),
    row('更新', status, buttons),
    u.latest?.notes && h('details', { class: 'notes' }, h('summary', {}, `${u.latest.version} 改了什么`), h('pre', {}, u.latest.notes)),
    u.installed && row('有新版时', { silent: '后台下载、核对校验码,没人用的时候换上,不弹窗。换不成会退回原来那版', ask: '页面右上角和托盘会提醒,点了才更新', off: '不联网查,想更新时自己点「检查更新」' }[u.mode],
      h('div', { class: 'seg', role: 'group', 'aria-label': '有新版时' }, modes.map(([v, t]) => h('button', { type: 'button', class: v === u.mode ? 'on' : '', 'aria-pressed': String(v === u.mode), onclick: () => v !== u.mode && save({ update: v }) }, t)))),
    row('反馈', '遇到问题、有建议都可以说,加好友时备注「扣扣米额度表」', h('span', {}, 'QQ ', h('b', {}, QQ)), h('button', { class: 'btn small', onclick: () => copy(QQ) }, '复制')),
    row('主页', '', HOMES.map(([name, url]) => link(name, url))),
    row('许可', '本工具按 GPL-3.0 开源,免费使用', link('许可全文', '/licenses')),
    h('p', { class: 'muted' }, '任务栏嵌入的办法来自 OpenTokenUsage(MIT);token 单价来自 LiteLLM 的公开价目表(MIT)。各家的名字和图标归各家所有,本工具和它们没有隶属关系。'));
}

// ---------- 帮助 ----------
const KEYS = [['1 – 5', '切换上面五个页面'], ['R', '全部刷新一次']];
const questions = (state) => [
  ['数字多久更新一次', `每 ${state.settings.refreshEvery} 分钟所有 AI 一起查一次,「设置」里能改。查得太勤各家会限流,遇到限流会自己放慢,顺利了再缩回来。想马上看就点右上角「全部刷新」。`],
  ['额度条上的竖线是什么', '时间进度。按平均速度用,现在应该用到竖线那里。用得比时间快,名字旁边会标「偏快」。'],
  ['为什么有的账号单独写着“几分钟前”', '这一次没查成功,显示的是上次的数字。账号右边会说明原因,过一会儿会自己再试。'],
  ['手机和网页上用掉的算不算', '额度算,因为直接问的是官方。token 消耗只统计这台电脑上的记录,网页和手机上的不在里面。几台电脑可以在「设置」里合并。'],
  ['折算的美元是我花的钱吗', '不是。那是同样的 token 按 API 单价要花多少,订阅用户不按这个付钱。'],
  ['会不会上传我的数据', '不会。账号、密钥和记录都只存在这台电脑上。联网只做四件事:向各家查额度、下载公开价目表、查有没有新版、看 Codex 有没有临时重置(加了 Codex 才看),后三样都能关。'],
  ['「双倍」是什么意思', 'Claude 官方的限时活动:期间用掉的只算一半,等于额度加倍。官网把活动时间发到这台电脑上的 Claude 里,这里照着显示,到点自己消失。百分比已经是加倍以后的,不用自己再算。'],
  ['Codex 的「临时重置」哪来的', 'OpenAI 管 Codex 的 Tibo 有时会提前给大家清零额度,消息只发在 X 上。时间由 tibosay.com 从他的发言整理,不是官方接口,可能有错。「这个号收到了」是看你自己的每周额度是不是在那时候重新起算的。'],
  ['API Key 存在哪', `明文存在 ${state.dataDir} 的 config.json 里,等同于密码,不要发给别人。`],
  ['悬浮窗找不到了', '「设置」→「常驻显示」里点「归位到主屏幕右下角」。托盘图标单击也能显示和隐藏它。'],
  ['悬浮窗卡住了或者显示不对', '托盘图标右键 →「重启整个工具」,几秒就好。悬浮窗点不动的话,「设置」最下面也有同样的按钮。'],
  ['怎么彻底退出', '托盘图标右键 →「退出整个工具」,或者「设置」最下面的「退出后台服务」。只关这个窗口的话,后台还会继续记录。'],
  ['换电脑或者重装', `把 ${state.dataDir} 整个文件夹拷过去,账号设置和历史都在里面。各家的登录多半要重新登一次。`],
  state.installed && ['怎么卸载', 'Windows「设置」→「应用」里找到「扣扣米 AI 额度表」。卸载时会问要不要连账号配置和统计记录一起删,默认留着。'],
].filter(Boolean);

export function renderHelp(view, state, { save, reload, go, find }) {
  const step = (n, title, text, button) => h('div', { class: 'step' }, h('i', {}, n), h('div', {}, h('b', {}, title), h('p', { class: 'muted' }, text), button));
  const start = h('section', { class: 'panel' }, h('h2', {}, '怎么开始'),
    step(1, '加账号', 'Claude、Codex、Antigravity 用官方命令行登录;Gemini 会弹出单独的浏览器窗口让你登;API 平台和 NovelAI 填 Key。同一家可以加好几个号。',
      h('div', { class: 'step-acts' }, h('button', { class: 'btn small', onclick: () => go('accounts') }, '去添加'), h('button', { class: 'btn small', onclick: find }, '找一找这台电脑上的'))),
    step(2, '看额度', '「额度」页一张卡片一个账号,「消耗统计」页看 token 用在哪、折算多少钱。要截图发给别人,先点右上角「隐藏账号」。'),
    step(3, '放在手边', '悬浮窗、任务栏、托盘都能看。悬浮窗点账号展开,拖动换位置,右键有菜单;托盘图标单击显示或隐藏悬浮窗,双击打开这个页面。', h('div', { class: 'step-acts' }, h('button', { class: 'btn small', onclick: () => go('settings') }, '去设置'))));
  const asks = h('section', { class: 'panel' }, h('h2', {}, '常见问题'), questions(state).map(([q, a]) => h('details', { class: 'ask' }, h('summary', {}, q), h('p', {}, a))));
  const keys = h('section', { class: 'panel' }, h('h2', {}, '快捷键'), KEYS.map(([k, t]) => h('div', { class: 'opt' }, h('span', {}, t), h('kbd', {}, k))));
  view.replaceChildren(h('div', { class: 'board' }, h('div', { class: 'stackup' }, start, asks), h('div', { class: 'stackup' }, about(state, save, reload), keys)));
}

// ---------- 找到了什么 ----------
/** 第一次启动显示在额度页最上面;以后从「账号」和「帮助」里点开 */
export function foundPanel(found, state, { close, reload }) {
  const nameOf = (type) => state.providers.find((p) => p.type === type)?.name || type;
  const added = state.accounts.filter((a) => a.canLogin && a.provider !== 'gemini');
  const waiting = [...found.logins.map((l) => ({ ...l, text: `${nameOf(l.provider)} 订阅`, from: l.from })), ...found.keys.map((k) => ({ ...k, text: k.name && k.provider === 'newapi' ? k.name : nameOf(k.provider) }))];
  const boxes = waiting.map((w) => h('input', { type: 'checkbox', checked: true, value: w.id }));
  const add = act(async () => {
    const ids = boxes.filter((b) => b.checked).map((b) => b.value);
    if (!ids.length) return toast('先勾上要加的');
    const { added: n } = await api('/api/found', { method: 'POST', body: { ids } });
    toast(`加了 ${n} 个,正在查询`);
    await close();
    await reload();
  });
  const line = (name, ...rest) => h('div', { class: 'found-line' }, h('span', { class: 'muted' }, name), h('div', {}, rest));
  return h('section', { class: 'panel found' },
    h('div', { class: 'panel-head' }, h('h2', {}, '在这台电脑上找到的'), h('button', { class: 'btn small', onclick: act(close) }, '知道了')),
    line('Agent', found.agents.length ? h('div', { class: 'found-chips' }, found.agents.map((a) => h('span', { class: 'chip' }, SOURCES[a.source]?.name || a.source, a.records ? h('span', { class: 'muted' }, ` ${tokens(a.records)} 条记录`) : '')))
      : h('span', { class: 'muted' }, '没找到,用过之后会自动出现')),
    line('订阅', added.length ? `${[...new Set(added.map((a) => a.providerName))].join('、')} 已经加好` : h('span', { class: 'muted' }, '没找到登着的,在「账号」页登录')),
    waiting.length ? line('还没加的', waiting.map((w, i) => h('label', { class: 'found-key' }, boxes[i], h('span', {}, w.text, h('small', { class: 'muted' }, w.from)))), h('button', { class: 'btn primary small', onclick: add }, '加上勾选的'))
      : line('API', h('span', { class: 'muted' }, '没有新找到的。Key 只在你点了「加上」以后才会存下来')),
    h('p', { class: 'muted' }, 'Gemini 网页版和 NovelAI 要自己登录或填密钥,在「账号」页添加。'));
}
