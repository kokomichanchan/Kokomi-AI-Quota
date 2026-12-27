// 多台电脑合并:每台把自己的用量(只有数字、模型名、项目名,没有对话内容)写进同一个文件夹,再读别的电脑写的
import fs from 'node:fs';
import path from 'node:path';
import zlib from 'node:zlib';
import { USAGE_UPSERT } from '../store.js';

const SUFFIX = '.aiq-usage.jsonl.gz';
const APP = 'koukoumi-ai-quota';
const COLUMNS = ['key', 'source', 'ts', 'model', 'project', 'session', 'input', 'cache_write', 'cache_write_1h', 'cache_read', 'output', 'reasoning', 'fast', 'ms', 'ttft'];

export function syncUsage(db, { dir, id, name }) {
  const getFile = db.prepare('SELECT size, mtime, state FROM files WHERE path=?');
  const setFile = db.prepare('INSERT INTO files VALUES(?,?,?,0,?) ON CONFLICT(path) DO UPDATE SET size=excluded.size, mtime=excluded.mtime, state=excluded.state');
  const upsert = db.prepare(USAGE_UPSERT);
  const failed = [];

  // 读别人的
  for (const entry of fs.readdirSync(dir)) {
    if (!entry.endsWith(SUFFIX) || entry === id + SUFFIX) continue;
    const file = path.join(dir, entry);
    try {
      const stat = fs.statSync(file);
      const mtime = Math.round(stat.mtimeMs);
      const prev = getFile.get('sync:in:' + file);
      if (prev && prev.size === stat.size && prev.mtime === mtime) continue;
      const [first, ...lines] = zlib.gunzipSync(fs.readFileSync(file), { maxOutputLength: 512 * 1024 * 1024 }).toString('utf8').split('\n');
      const head = JSON.parse(first);
      if (head.app !== APP || head.format !== 1 || head.id === id) continue;
      const machine = String(head.name || head.id).slice(0, 60);
      db.exec('BEGIN');
      try {
        for (const line of lines) {
          if (!line) continue;
          const [key, source, ts, model, project, session, ...numbers] = JSON.parse(line);
          upsert.run(String(key), String(source), '', Number(ts), String(model), String(project), String(session),
            ...numbers.slice(0, 9).map((v) => Number(v) || 0), machine);
        }
        setFile.run('sync:in:' + file, stat.size, mtime, machine);
        db.exec('COMMIT');
      } catch (e) {
        db.exec('ROLLBACK');
        throw e;
      }
    } catch (e) {
      failed.push(`${entry}: ${e.message}`);
    }
  }

  // 写自己的,内容没变就不重写
  const mine = path.join(dir, id + SUFFIX);
  const s = db.prepare(`SELECT count(*) c, coalesce(max(ts),0) t, total(input+cache_write+cache_read+output) v, total(ms+ttft) m
    FROM usage WHERE machine=''`).get();
  const signature = [name, s.c, s.t, s.v, s.m].join('|');
  if (getFile.get('sync:out:' + mine)?.state !== signature || !fs.existsSync(mine)) {
    const lines = [JSON.stringify({ app: APP, format: 1, id, name })];
    for (const row of db.prepare(`SELECT ${COLUMNS.join(',')} FROM usage WHERE machine='' ORDER BY ts`).iterate()) {
      lines.push(JSON.stringify(COLUMNS.map((c) => row[c])));
    }
    fs.writeFileSync(mine + '.tmp', zlib.gzipSync(lines.join('\n')));
    fs.renameSync(mine + '.tmp', mine);
    setFile.run('sync:out:' + mine, 0, 0, signature);
  }
  if (failed.length) throw new Error('有同步文件读不了:' + failed[0]);
}

/** 换了或清空同步文件夹:去掉从旧文件夹读来的记录 */
export function forgetSynced(db) {
  db.exec("DELETE FROM usage WHERE machine<>''; DELETE FROM files WHERE path LIKE 'sync:%'");
}
