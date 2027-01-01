// 把刚做好的安装包真的装一遍:装上、启动、问它版本、卸掉。node 打包/试装.mjs 安装包 [--widget]
// 装在临时文件夹里,账号配置和统计也用临时的;不加 --widget 就不会有窗口。
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawn } from 'node:child_process';

const setup = path.resolve(process.argv[2]);
const port = 47985;
const withWidget = process.argv.includes('--widget'); // 连悬浮窗一起试,会显示出来
const version = /v(\d+\.\d{2})\.exe$/.exec(setup)[1];
const T = fs.mkdtempSync(path.join(os.tmpdir(), 'aiq-try-'));
const dir = path.join(T, '装 这里 한글 é'); // 混着几种文字:哪国语言的系统都有不认识的字
const exe = path.join(dir, '扣扣米AI额度表.exe');
const env = { ...process.env, AIQ_SETUP_SANDBOX: path.join(T, 'shell'), AIQ_HOME: path.join(T, 'data'), AIQ_PORT: String(port), AIQ_STARTUP_DIR: path.join(T, '启动'), USERPROFILE: T, ...withWidget ? {} : { AIQ_NO_WIDGET: '1' } };
const run = (file, args) => new Promise((done, fail) => spawn(file, args, { env, stdio: 'ignore' }).on('error', fail).on('exit', done));
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const url = `http://127.0.0.1:${port}`;
const ping = async () => { try { return (await (await fetch(`${url}/api/ping`, { signal: AbortSignal.timeout(2000) })).json()).version; } catch { return ''; } };
const must = (what, ok) => { console.log(`${ok ? '好' : '不行'} ${what}`); if (!ok) process.exitCode = 1; return ok; };

const has = (...at) => fs.existsSync(path.join(T, ...at));
fs.mkdirSync(env.AIQ_SETUP_SANDBOX);
fs.mkdirSync(env.AIQ_STARTUP_DIR);
try {
  must('安装', await run(setup, ['/silent', '/nostart', `/dir=${dir}`]) === 0 && fs.existsSync(exe));
  must('快捷方式', has('shell', 'Desktop', '扣扣米 AI 额度表.lnk') && has('shell', 'Programs', '扣扣米 AI 额度表.lnk'));
  await run(exe, ['--background']);
  let got = '';
  for (let i = 0; i < 100 && !(got = await ping()); i++) await sleep(300);
  must(`启动,版本是 ${version}`, got === version);
  must('页面打得开', (await (await fetch(url)).text()).includes('扣扣米'));
  const state = async () => (await fetch(`${url}/api/state`)).json();
  must('状态正常', (await state()).installed === true);
  for (let i = 0; i < 60 && !fs.readdirSync(env.AIQ_STARTUP_DIR).length; i++) await sleep(300);
  must('开机自启', fs.readdirSync(env.AIQ_STARTUP_DIR).length === 1);
  if (withWidget) {
    await sleep(12000);
    const w = (await state()).widget;
    must(`悬浮窗开着${w.error ? ':' + w.error : ''}`, w.running && !w.error);
  }
} catch (e) {
  must(e.message, false);
} finally {
  if (fs.existsSync(exe)) await run(exe, ['--uninstall', '--quiet']);
  for (let i = 0; i < 60 && (await ping() || fs.existsSync(path.join(dir, 'versions'))); i++) await sleep(300);
  must('卸载干净', !(await ping()) && !fs.existsSync(path.join(dir, 'versions')) && !fs.readdirSync(env.AIQ_STARTUP_DIR).length && !has('shell', 'Desktop', '扣扣米 AI 额度表.lnk'));
  try { fs.rmSync(T, { recursive: true, force: true, maxRetries: 10, retryDelay: 200 }); } catch {}
}
