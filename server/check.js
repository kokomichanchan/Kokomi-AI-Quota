// 「检查」按钮:照表单里填的查一次,不保存,只把查到的写成一行话
import { cleanFields } from './accounts.js';
import { byType } from './providers/index.js';
import { amountText, inOrder, rateText } from '../web/format.js';

export async function checkAccount(config, { provider: type, id, fields }) {
  const saved = config.accounts.find((a) => a.id === id && a.provider === type);
  const provider = byType[type];
  if (!provider || provider.login) throw new Error('这个平台不能这样检查');
  const clean = cleanFields(provider, fields && typeof fields === 'object' ? fields : {}, saved?.fields);
  try {
    const s = await provider.query({ id: '', provider: type, fields: clean }, { settings: config.settings, previous: null, freshByIdentity: () => null });
    const text = [
      s.plan && `${provider.nameOf?.(clean) || provider.name} ${s.plan}`,
      ...inOrder(s.windows).map((w) => [`${w.label}剩 ${Math.round(100 - w.usedPercent)}%`, w.detail, rateText(w)].filter(Boolean).join(',')),
      ...s.balances.map((b) => `${b.label} ${amountText(b)}`),
      ...s.notes,
    ].filter(Boolean).join(' · ');
    return { ok: true, text: text || '可以用' };
  } catch (e) {
    return { ok: false, text: e.code ? e.message : '没查成,稍后再试' };
  }
}
