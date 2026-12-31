// 接力:先把另一个后台进程叫起来候着,它准备好了这边才让位。更新(swap.js)和重启(main.js)都用它
import fs from 'node:fs';
import path from 'node:path';
import { spawn } from 'node:child_process';
import { DATA_DIR } from './store.js';

/** 启动一个后台进程,等它说准备好了。程序坏了在这一步就会露馅,正在跑的那个不受影响 */
export function launch(main, cwd) {
  const log = fs.openSync(path.join(DATA_DIR, 'service.log'), 'a');
  const child = spawn(process.execPath, ['--disable-warning=ExperimentalWarning', main], {
    cwd, detached: true, windowsHide: true, stdio: ['ignore', log, log, 'ipc'], env: { ...process.env, AIQ_HANDOVER: '1' },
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

/** 被叫起来的这一头:候着,等对方把端口和悬浮窗交过来。不是接力启动的就返回 null */
export async function takeOver() {
  if (!process.env.AIQ_HANDOVER || !process.send) return null;
  delete process.env.AIQ_HANDOVER;
  const given = await new Promise((resolve) => {
    const orphan = () => process.exit(1); // 对方没了,别自己跑起来
    process.once('disconnect', orphan);
    process.once('message', (message) => { process.off('disconnect', orphan); resolve(message); });
    process.send('ready');
  });
  if (process.connected) process.disconnect();
  // 重启时对方要收到这一声才退出:等它真的走了,再去碰数据库和端口
  for (const end = Date.now() + 10e3; given.after && alive(given.after) && Date.now() < end;) await new Promise((resolve) => setTimeout(resolve, 20));
  return given;
}

export const alive = (pid) => { try { process.kill(pid, 0); return true; } catch { return false; } };
