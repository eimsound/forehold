import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { isUint8Array } from 'node:util/types';
import { runInNewContext } from 'node:vm';

const html = readFileSync(new URL('../../src/Forehold.Web/wwwroot/index.html', import.meta.url), 'utf8');
const script = html.match(/<script type="module">([\s\S]*?)<\/script>/)[1];

async function page(language = 'en') {
  const events = {};
  const requests = [];
  const status = {};
  let observer;
  const host = {
    attributes: new Set(),
    hasAttribute(name) { return this.attributes.has(name); },
    setAttribute(name) {
      this.attributes.add(name);
      if (observer?.filter.includes(name)) observer.callback();
    },
    addEventListener(name, callback) { events[name] = callback; }
  };
  const context = {
    navigator: { language },
    document: { getElementById: id => id === 'fuju' ? host : status },
    history: { replaceState(state) { this.state = state; } },
    location: { reload() { this.reloaded = true; } },
    MutationObserver: class {
      constructor(callback) { this.callback = callback; }
      observe(target, options) {
        assert.equal(target, host);
        assert.ok(options.attributes);
        this.filter = options.attributeFilter;
        observer = this;
      }
      disconnect() { observer = null; }
    },
    BroadcastChannel: class {
      constructor() { events.logout = () => this.onmessage(); }
      postMessage() { events.broadcast = true; }
    },
    addEventListener(name, callback) { events[name] = callback; },
    window: { open(...args) { events.opened = args; } },
    async fetch(url, options) {
      requests.push([url, options]);
      if (requests.length === 1) throw new Error('keepalive unavailable');
    }
  };
  await runInNewContext(`(async () => {${script.replace("await import('./fuju.js')", '')}})()`, context);
  return { ...context, events, host, requests, status };
}

test('attribute-only startup failure uses the page language with English fallback', async () => {
  for (const language of ['zh-Hans', 'fr']) {
    const { host, status } = await page(language);
    assert.equal(status.textContent, undefined);
    host.setAttribute('data-fuju-failed', '');
    assert.equal(status.textContent, language === 'zh-Hans'
      ? '无法启动 Forehold，请刷新页面。' : 'Forehold could not start. Reload the page.');
  }
});

test('avatar selection bounds reads and leaves workspace cleanup intact', async () => {
  const { document, navigator, forehold, requests, events } = await page();
  forehold.open('page');
  forehold.open('workspace');
  let file;
  document.createElement = tag => {
    assert.equal(tag, 'input');
    return {
      oncancel: null,
      click() {
        assert.equal(this.type, 'file');
        assert.equal(this.accept, 'image/png,image/jpeg,image/webp');
        if (!file) return this.oncancel();
        this.files = [file];
        this.onchange();
      }
    };
  };
  const png = readFileSync(new URL('../../src/Forehold.UI/Assets/forehold.png', import.meta.url));
  const pick = () => forehold.pickAvatar(png.length);
  assert.equal((await pick()).bytes, undefined);
  file = new Blob([png], { type: 'image/png' });
  const { bytes } = await pick();
  assert.ok(isUint8Array(bytes));
  assert.deepEqual(Buffer.from(bytes), png);

  let reads = 0;
  for (const [type, size] of [['image/png', 0], ['image/jpeg', png.length + 1], ['image/svg+xml', 1]]) {
    file = { type, size, arrayBuffer() { reads++; } };
    await assert.rejects(pick(), /Invalid image/);
  }
  assert.equal(reads, 0);
  navigator.userActivation = { isActive: false };
  await assert.rejects(pick(), /Picker unavailable/);
  assert.equal(requests.length, 0);
  events.pagehide();
  assert.deepEqual(requests.map(([url, request]) => [url, request.headers['X-Forehold-Tab']]),
    [['/workspace/close', 'page'], ['/workspace/close', 'workspace']]);
});

test('pagehide attempts every active workspace once even if a fetch fails', async () => {
  const { events, forehold, requests, host } = await page();
  for (const id of ['page', 'first', 'first', 'second', 'closed']) forehold.open(id);
  forehold.forget('closed');
  assert.equal(requests.length, 0);
  events.pagehide();
  events.pagehide();
  assert.ok(host.hidden && host.inert);
  assert.deepEqual(requests.map(([, request]) => request.headers['X-Forehold-Tab']), ['page', 'first', 'second']);
  for (const [url, request] of requests) {
    assert.equal(url, '/workspace/close');
    assert.equal(request.method, 'POST');
    assert.equal(request.body, '{}');
    assert.equal(request.keepalive, true);
    assert.equal(request.credentials, 'same-origin');
    assert.equal(request.redirect, 'error');
    assert.equal(request.headers['X-Forehold-Web'], '1');
  }
});

test('logout and expiration clear ids while a failed logout keeps pagehide cleanup', async () => {
  for (const reason of ['signed-out', 'expired', 'logout-failed', 'broadcast']) {
    const { events, forehold, history, location, requests } = await page();
    forehold.open('page');
    forehold.open('workspace');
    if (reason === 'broadcast') events.logout();
    else forehold.reset(reason);
    assert.equal(history.state, reason === 'broadcast' ? 'signed-out' : reason);
    assert.equal(location.reloaded, true);
    assert.equal(!!events.broadcast, reason === 'signed-out');
    events.pagehide();
    assert.equal(requests.length, reason === 'logout-failed' ? 2 : 0);
  }
});

test('only a workspace forward link opens the browser proxy', async () => {
  const { forehold, events } = await page();
  assert.doesNotMatch(html, /XMLHttpRequest|commitProfile|foreholdSyncPost/);
  const path = '/workspace/forward/8cb30500-0858-4993-967a-21542154dba6/handle/';
  forehold.openForward('https://other.example/');
  assert.equal(events.opened, undefined);
  forehold.openForward(path);
  assert.deepEqual(events.opened, [path, '_blank', 'noopener']);
});
