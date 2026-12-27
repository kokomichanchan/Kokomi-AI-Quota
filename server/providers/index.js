import claude from './claude.js';
import codex from './codex.js';
import antigravity from './antigravity.js';
import gemini from './gemini.js';
import novelai from './novelai.js';
import apiProviders from './apikey.js';

export const PROVIDERS = [claude, codex, antigravity, gemini, novelai, ...apiProviders];
export const byType = Object.fromEntries(PROVIDERS.map((p) => [p.type, p]));
