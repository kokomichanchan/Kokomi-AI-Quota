// 把刚做好的安装包真的装一遍:装上、启动、问它版本、卸掉。node 打包/试装.mjs 安装包 [端口]
// 装在临时文件夹里,账号配置和统计也用临时的;不开悬浮窗,不弹窗口。
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawn } from 'node:child_process';

const setup = path.resolve(process.argv[2]);
const port = Number(process.argv[3]) || 47985;
const version = /v(\d+\.\d{2})\.exe$/.exec(setup)[1];
const T = fs.mkdtempSync(path.join(os.tmpdir(), 'aiq-try-'));
const dir = path.join(T, '装 这里');
const exe = path.join(dir, '扣扣米AI额度表.exe');
const env = { ...process.env, AIQ_SETUP_SANDBOX: path.join(T, 'shell'), AIQ_HOME: path.join(T, 'data'), AIQ_PORT: String(port), AIQ_NO_WIDGET: '1', AIQ_STARTUP_DIR: T, USERPROFILE: T };
const run = (file, args) => new Promise((done, fail) => spawn(file, args, { env, stdio: 'ignore' }).on('error', fail).on('exit', done));
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const url = `http://127.0.0.1:${port}`;
const ping = async () => { try { return (await (await fetch(`${url}/api/ping`, { signal: AbortSignal.timeout(2000) })).json()).version; } catch { return ''; } };
const must = (what, ok) => { console.log(`${ok ? '好' : '不行'} ${what}`); if (!ok) process.exitCode = 1; return ok; };

fs.mkdirSync(env.AIQ_SETUP_SANDBOX);
try {
  must('安装', await run(setup, ['/silent', '/nostart', `/dir=${dir}`]) === 0 && fs.existsSync(exe));
  await run(exe, ['--background']);
  let got = '';
  for (let i = 0; i < 100 && !(got = await ping()); i++) await sleep(300);
  must(`启动,版本是 ${version}`, got === version);
  must('页面打得开', (await (await fetch(url)).text()).includes('扣扣米'));
  must('状态正常', (await (await fetch(`${url}/api/state`)).json()).installed === true);
} catch (e) {
  must(e.message, false);
} finally {
  if (fs.existsSync(exe)) await run(exe, ['--uninstall', '--quiet']);
  for (let i = 0; i < 60 && (await ping() || fs.existsSync(path.join(dir, 'runtime'))); i++) await sleep(300);
  must('卸载干净', !(await ping()) && !fs.existsSync(path.join(dir, 'runtime')));
  try { fs.rmSync(T, { recursive: true, force: true, maxRetries: 10, retryDelay: 200 }); } catch {}
}
