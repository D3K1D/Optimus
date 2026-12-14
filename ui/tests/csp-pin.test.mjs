// node --test ui/tests/   — S-10 (defence in depth): the page's Content Security Policy is pinned. Some approvals are one
// page call each, so the page must never load script from anywhere but its own files. A change here is a security change.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, readdirSync } from 'node:fs';

const CSP = "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; font-src 'self'; img-src 'self' data:; " +
  "connect-src 'self'; frame-src 'none'; object-src 'none'; base-uri 'none'";

test('S-10: index.html carries exactly the pinned Content Security Policy, once, before any script', () => {
  const html = readFileSync(new URL('../index.html', import.meta.url), 'utf8');
  const metas = [...html.matchAll(/<meta\s+http-equiv="Content-Security-Policy"\s+content="([^"]*)"\s*\/?>/gi)];
  assert.equal(metas.length, 1);
  assert.equal(metas[0][1], CSP);
  const firstScript = html.search(/<script\b/i);
  assert.ok(firstScript < 0 || metas[0].index < firstScript, 'the policy comes before the first script');
  assert.doesNotMatch(html, /<script\b(?![^>]*\bsrc=)[^>]*>\s*\S/i, 'no inline script (script-src has no unsafe-inline)');
  assert.doesNotMatch(html, /\son[a-z]+\s*=/i, 'no inline event handlers');
});

test('S-10: every page shipped beside it carries the same policy', () => {
  const dir = new URL('../', import.meta.url);
  for (const name of readdirSync(dir).filter((n) => n.endsWith('.html'))) {
    const html = readFileSync(new URL(name, dir), 'utf8');
    assert.ok(html.includes('content="' + CSP + '"'), name + ' has the pinned policy');
  }
});
