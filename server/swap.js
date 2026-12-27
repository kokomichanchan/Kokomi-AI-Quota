// 换版本的“监工”,由旧版启动、独立运行:
//   1. 先把新版叫起来候着(程序坏了在这一步就会露馅,旧版完全不受影响)
//   2. 请旧版让位,备份配置和统计,放行新版
//   3. 新版能正常应答才算换成;否则停掉它,还原备份,把旧版重新叫起来
import fs from 'node:fs';
import path from 'node:path';
import { spawn, spawnSync } from 'node:child_process';
import { DATA_DIR } from './store.js';

const job = JSON.parse(process.argv[2]);
const RESULT = path.join(DATA_DIR, 'update-result.json');
const BACKUP = path.join(DATA_DIR, 'backup-before-update');
const KEEP = ['config.json', 'prices.json', 'data.db', 'data.db-wal'];
const base = `http://127.0.0.1:${job.port}`;

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
const alive = (pid) => { try { process.kill(pid, 0); return true; } catch { return false; } };
const say = (text) => console.log(`${new Date().toISOString()} ${text}`);

async function until(ms, test) {
  for (const end = Date.now() + ms; Date.now() < end; await sleep(40)) if (await test()) return true;
  return false;
}
const ask = (route, body) => fetch(base + route, {
  signal: AbortSignal.timeout(5000), ...body && { method: 'POST', headers: { 'X-AIQ': '1', 'Content-Type': 'application/json' }, body: JSON.stringify(body) },
});

/** 启动一版,等它说准备好了 */
function launch(version) {
  const log = fs.openSync(path.join(DATA_DIR, 'service.log'), 'a');
  const child = spawn(process.execPath, ['--disable-warning=ExperimentalWarning', path.join(job.root, 'versions', version, 'server', 'main.js')], {
    cwd: job.root, detached: true, windowsHide: true, stdio: ['ignore', log, log, 'ipc'], env: { ...process.env, AIQ_HANDOVER: '1' },
  });
  fs.closeSync(log);
  child.died = false;
  const ready = new Promise((resolve, reject) => {
    child.once('message', resolve);
    child.once('error', reject);
    child.once('exit', (code) => { child.died = true; reject(new Error(`一启动就退出了(${code})`)); });
    setTimeout(() => reject(new Error('启动太慢')), 30e3).unref();
  });
  ready.catch(() => {});
  return { child, ready };
}
const stop = async (child) => {
  if (child.died) return;
  spawnSync('taskkill', ['/pid', String(child.pid), '/F'], { windowsHide: true });
  await until(5000, () => !alive(child.pid));
};
/** 它真的在干活:应答的是这一版,状态和悬浮窗的数据都拼得出来 */
const works = (child, version) => until(process.env.AIQ_UPDATE_EVERY ? 8e3 : 40e3, async () => {
  if (child.died) throw new Error('启动后又退出了');
  try {
    if ((await (await ask('/api/ping')).json()).version !== version) return false;
    for (const route of ['/api/state', '/api/widget']) if (!(await ask(route)).ok) return false;
    return true;
  } catch { return false; }
});

function backUp() {
  fs.rmSync(BACKUP, { recursive: true, force: true });
  fs.mkdirSync(BACKUP, { recursive: true });
  for (const name of KEEP) if (fs.existsSync(path.join(DATA_DIR, name))) fs.copyFileSync(path.join(DATA_DIR, name), path.join(BACKUP, name));
}
function putBack() {
  for (const name of [...KEEP, 'data.db-shm']) {
    const saved = path.join(BACKUP, name);
    if (fs.existsSync(saved)) fs.copyFileSync(saved, path.join(DATA_DIR, name));
    else if (name.startsWith('data.db-')) fs.rmSync(path.join(DATA_DIR, name), { force: true });
  }
}
const finish = (ok, reason = '') => {
  say(ok ? `换成了 ${job.to}` : `没换成:${reason}`);
  fs.writeFileSync(RESULT + '.tmp', JSON.stringify({ ok, version: job.to, from: job.from, reason, at: Date.now() }));
  fs.renameSync(RESULT + '.tmp', RESULT);
};

say(`${job.from} → ${job.to}`);
const next = launch(job.to);
try {
  await next.ready;
} catch (e) {
  await stop(next.child);
  finish(false, e.message);
  process.exit(1);
}

// 旧版让位:交出端口、数据库和悬浮窗
let widget = null;
try { widget = (await (await ask('/api/quit', { handover: true })).json()).widget; } catch (e) { say(`旧版没应答:${e.message}`); }
if (!await until(10e3, () => !alive(job.pid))) {
  await stop(next.child);
  finish(false, '旧版没有退出');
  process.exit(1);
}
const left = Date.now();
let saved = false;
try {
  backUp();
  saved = true;
  next.child.send({ port: job.port, widget });
  if (!await works(next.child, job.to)) throw new Error('启动后一直没有应答');
  say(`空档 ${Date.now() - left} 毫秒`);
  fs.writeFileSync(path.join(job.root, 'current.txt.tmp'), job.to);
  fs.renameSync(path.join(job.root, 'current.txt.tmp'), path.join(job.root, 'current.txt'));
  finish(true);
  // Windows「应用」列表里的版本号也跟着改(没登记过就不管)
  const key = `HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\KokomiAIQuota${process.env.AIQ_SETUP_SANDBOX ? '-test' : ''}`;
  if (spawnSync('reg', ['query', key], { windowsHide: true, stdio: 'ignore' }).status === 0) spawnSync('reg', ['add', key, '/v', 'DisplayVersion', '/d', job.to, '/f'], { windowsHide: true, stdio: 'ignore' });
  // 只留现在这一版和上一版。删不掉的(还有程序在用)下次再说
  for (const name of fs.readdirSync(path.join(job.root, 'versions'))) {
    if (name === job.to || name === job.from) continue;
    try { fs.rmSync(path.join(job.root, 'versions', name), { recursive: true, force: true }); } catch {}
  }
} catch (e) {
  await stop(next.child);
  if (saved) putBack();
  finish(false, e.message);
  const old = launch(job.from);
  await old.ready;
  old.child.send({ port: job.port, widget });
  say(await works(old.child, job.from).catch(() => false) ? `已退回 ${job.from}` : '旧版也没能启动');
}
process.exit(0);
