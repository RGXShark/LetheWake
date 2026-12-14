import { $, esc, fmtNumber, loadLanguage, setTheme, state, t } from './ui.js';
import { icon, drawFlow, lineage, dayMark } from './visuals.js';

const labels = (id, ...args) => t('web.catalog.' + id, ...args);
const byId = (id) => $('catalog-' + id);
const namespace = 'http://www.w3.org/2000/svg';
const groups = ['identity', 'status', 'markers', 'data', 'monitor', 'controls'];
const monitor = new Set(['activity', 'tasks', 'logs', 'settings', 'bell', 'clock', 'alert', 'play', 'stop']);
const data = new Set([
  'database',
  'table',
  'partition',
  'repair',
  'inspect',
  'sync',
  'pipeline',
  'wide',
  'link',
  'code',
  'eye',
]);
const symbols = new Map();

// The gallery deliberately does not use any project config, history, or connection data.
const samples = [
  { date: '12/09', kind: 'ok', source: 13086, target: 13086 },
  { date: '12/10', kind: 'review', source: 9849, target: 9848 },
  { date: '12/11', kind: 'issue', source: 12840, target: 12793 },
  { date: '12/12', kind: 'unknown', source: null, target: null },
];

function groupOf(id) {
  if (id === 'wordmark') return 'identity';
  if (id.startsWith('status-')) return 'status';
  if (id.startsWith('day-') || id.startsWith('node-')) return 'markers';
  if (monitor.has(id)) return 'monitor';
  if (data.has(id)) return 'data';
  return 'controls';
}

function purpose(id) {
  const key = 'web.catalog.symbol.' + id;
  return state.messages[key] || id;
}

function previewDay(kind) {
  const d = samples.find((item) => item.kind === kind);
  if (!d) return;
  const outcome = purpose('day-' + (kind === 'issue' ? 'fail' : kind));
  byId('plate').dataset.mode = kind;
  byId('source-count').textContent = fmtNumber(d.source);
  byId('target-count').textContent = fmtNumber(d.target);
  const delta = d.target === null ? null : d.target - d.source;
  byId('diff').textContent = delta === null ? '—' : fmtNumber(delta);
  byId('unit').textContent = delta === null ? '' : labels('rows');
  byId('state').textContent = outcome;
  byId('before').textContent = kind === 'review' ? labels('before') : '';
  byId('days')
    .querySelectorAll('button')
    .forEach((b) => b.setAttribute('aria-pressed', String(b.dataset.kind === kind)));
  byId('lineage').innerHTML = `
        <div class="catalog-inputs">
            <div><strong>${esc(labels('orders'))}</strong><span class="small ${kind === 'issue' ? 'issue' : ''}">${esc(outcome)}</span></div>
            <div><strong>${esc(labels('products'))}</strong><span class="small">${esc(purpose('day-ok'))}</span></div>
        </div>
        ${lineage(2, [kind === 'issue', false])}
        <div class="related"><b>${esc(labels('orderView'))}</b><span class="small">${esc(labels(kind === 'ok' ? 'matched' : 'upstream'))}</span></div>`;
}

function changeDemo(mode) {
  byId('flow').hidden = mode !== 'flow';
  byId('lineage').hidden = mode !== 'lineage';
  byId('switch')
    .querySelectorAll('button')
    .forEach((b) => b.setAttribute('aria-pressed', String(b.dataset.demo === mode)));
  if (mode === 'flow') drawFlow(byId('plate'));
}

function showDemos() {
  byId('switch').setAttribute('role', 'group');
  byId('switch').setAttribute('aria-label', labels('preview'));
  byId('switch')
    .querySelectorAll('button')
    .forEach((b) => {
      b.textContent = labels(b.dataset.demo);
      b.onclick = () => changeDemo(b.dataset.demo);
    });
  byId('downstream').innerHTML = `<span><span class="type">${esc(labels('downstream'))}</span>
        <strong>${esc(labels('orderView'))}${icon('external', 15)}</strong></span>`;
  byId('downstream').onclick = () => {
    changeDemo('lineage');
    byId('switch').querySelector('[data-demo="lineage"]').focus({ preventScroll: true });
  };
  byId('days').setAttribute('aria-label', labels('timeline'));
  byId('days').style.setProperty('--days', samples.length);
  byId('days').innerHTML = samples
    .map(
      ({ kind, date }) => `
        <button type="button" data-kind="${kind}">
            ${dayMark(kind)}<span class="day-label">${date}<span class="day-state">${esc(purpose('day-' + (kind === 'issue' ? 'fail' : kind)))}</span></span>
        </button>`
    )
    .join('');
  byId('days').onclick = (e) => {
    const button = e.target.closest('button');
    if (button) previewDay(button.dataset.kind);
  };
  previewDay('issue');
  changeDemo('flow');
  new ResizeObserver(() => drawFlow(byId('plate'))).observe(byId('plate'));
}

function paintTheme() {
  const dark = document.documentElement.dataset.theme === 'dark';
  byId('theme').innerHTML = icon(dark ? 'sun' : 'moon');
  byId('theme').setAttribute('aria-label', labels(dark ? 'light' : 'dark'));
  byId('theme').title = byId('theme').getAttribute('aria-label');
}

function localize() {
  document.title = labels('title') + ' · LetheWake';
  byId('back').innerHTML = icon('arrow-left', 16) + esc(labels('back'));
  byId('lang').textContent = labels('lang');
  byId('lang').href = '?lang=' + (state.lang === 'zh-CN' ? 'en-US' : 'zh-CN');
  byId('lang').hidden = false;
  byId('theme').hidden = false;
  byId('theme').onclick = () => {
    setTheme(document.documentElement.dataset.theme === 'dark' ? 'light' : 'dark');
    paintTheme();
  };
  paintTheme();
  byId('title').textContent = labels('title');
  byId('all').innerHTML = icon('download', 16) + esc(labels('exportAll'));
  byId('sample').textContent = labels('sample');
  byId('icons').textContent = labels('icons');
  byId('empty').textContent = labels('empty');
  byId('search-icon').innerHTML = icon('search', 16);
  byId('search').placeholder = labels('search');
  byId('search').setAttribute('aria-label', labels('search'));
}

async function loadSymbols() {
  const response = await fetch('/symbols.svg', { cache: 'no-store' });
  if (!response.ok) throw new Error('HTTP ' + response.status);
  const doc = new DOMParser().parseFromString(await response.text(), 'image/svg+xml');
  for (const symbol of doc.querySelectorAll('symbol[id][viewBox]')) {
    if (/^[a-z0-9-]+$/.test(symbol.id)) symbols.set(symbol.id, symbol);
  }
  if (!symbols.size) throw new Error('symbols.svg');
}

function renderGallery() {
  const query = byId('search').value.trim().toLowerCase();
  const entries = [...symbols.keys()].filter((id) =>
    [id, purpose(id), labels('group.' + groupOf(id))].some((term) => term.toLowerCase().includes(query))
  );
  byId('empty').hidden = entries.length !== 0;
  byId('count').textContent = query ? entries.length + ' / ' + symbols.size : symbols.size;
  byId('groups').innerHTML = groups
    .map((group) => {
      const ids = entries.filter((id) => groupOf(id) === group);
      if (!ids.length) return '';
      const items = ids
        .map((id) => {
          const name = purpose(id);
          const glyph =
            id === 'wordmark'
              ? `<svg class="catalog-wordmark" viewBox="${esc(symbols.get(id).getAttribute('viewBox'))}" aria-hidden="true"><use href="/symbols.svg#wordmark"/></svg>`
              : icon(id, 23);
          return `<button type="button" data-symbol="${id}" aria-label="${esc(labels('export', name))}" class="catalog-item">
                <span class="catalog-art">${glyph}</span>
                <span class="catalog-label">${esc(name)}<span class="mono">${id}</span></span>
                ${icon('download', 14)}
            </button>`;
        })
        .join('');
      return `<section class="catalog-group"><h3>${esc(labels('group.' + group))}</h3>
            <div class="catalog-list">${items}</div></section>`;
    })
    .join('');
}

function svgNode(tag, attributes) {
  const node = document.createElementNS(namespace, tag);
  for (const [name, value] of Object.entries(attributes)) node.setAttribute(name, value);
  return node;
}

// The sprite inherits its line style from visuals.css. Embed that same style when
// exporting, so downloaded geometry also renders in a plain SVG viewer.
function svgDocument(viewBox, label) {
  const [, , width, height] = viewBox.split(/[\s,]+/).map(Number);
  const style = getComputedStyle(byId('all').querySelector('.icon'));
  const root = svgNode('svg', {
    viewBox,
    width,
    height,
    fill: 'none',
    stroke: 'currentColor',
    color: getComputedStyle($('catalog')).color,
    'stroke-width': parseFloat(style.strokeWidth),
    'stroke-linecap': style.strokeLinecap,
    'stroke-linejoin': style.strokeLinejoin,
  });
  const title = svgNode('title', {});
  title.textContent = label;
  root.append(title);
  return root;
}

function download(file, svg) {
  const blob = new Blob([new XMLSerializer().serializeToString(svg)], {
    type: 'image/svg+xml;charset=utf-8',
  });
  const a = document.createElement('a');
  a.href = URL.createObjectURL(blob);
  a.download = file;
  document.body.append(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(a.href), 1000);
}

function downloadSymbol(button) {
  const symbol = symbols.get(button.dataset.symbol);
  const doc = svgDocument(symbol.getAttribute('viewBox'), purpose(symbol.id));
  doc.setAttribute('color', getComputedStyle(button.querySelector('.catalog-art')).color);
  if (symbol.id === 'wordmark') doc.setAttribute('stroke-linecap', 'butt');
  for (const child of symbol.children) doc.append(child.cloneNode(true));
  download(symbol.id + '.svg', doc);
}

function downloadSprite() {
  // Keep the original ids addressable with <use>, plus a visible contact sheet
  // for browsers that do not display a bare collection of <symbol> definitions.
  const items = [...symbols.keys()].filter((id) => id !== 'wordmark');
  const columns = 8;
  const cell = 44;
  const width = columns * cell;
  const height = Math.ceil(items.length / columns) * cell + 60;
  const root = svgDocument(`0 0 ${width} ${height}`, labels('title'));
  root.append(
    svgNode('rect', { width, height, fill: getComputedStyle(document.body).backgroundColor, stroke: 'none' })
  );
  const defs = svgNode('defs', {});
  for (const sym of symbols.values()) defs.append(sym.cloneNode(true));
  root.append(defs);
  const size = (id) =>
    symbols
      .get(id)
      .getAttribute('viewBox')
      .split(/[\s,]+/)
      .slice(2)
      .map(Number);
  if (symbols.has('wordmark')) {
    const [w, h] = size('wordmark');
    root.append(
      svgNode('use', {
        href: '#wordmark',
        x: (width - w) / 2,
        y: 20,
        width: w,
        height: h,
        'stroke-linecap': 'butt',
      })
    );
  }
  items.forEach((id, index) => {
    const [w, h] = size(id);
    root.append(
      svgNode('use', {
        href: '#' + id,
        x: (index % columns) * cell + (cell - w) / 2,
        y: 60 + Math.floor(index / columns) * cell + (cell - h) / 2,
        width: w,
        height: h,
      })
    );
  });
  download('lethewake-symbols.svg', root);
}

async function init() {
  setTheme(localStorage.getItem('lethewake_theme') || 'light');
  const lang = new URLSearchParams(location.search).get('lang') === 'en-US' ? 'en-US' : 'zh-CN';
  await loadLanguage(lang);
  localize();
  await loadSymbols();
  byId('content').hidden = byId('all').hidden = false;
  showDemos();
  renderGallery();
  byId('search').oninput = renderGallery;
  byId('all').onclick = downloadSprite;
  byId('groups').onclick = (e) => {
    const button = e.target.closest('[data-symbol]');
    if (button) downloadSymbol(button);
  };
}

init().catch((error) => {
  const message = state.messages['web.catalog.error'] || 'SVG';
  byId('error').hidden = false;
  byId('error').innerHTML =
    `${esc(message)} · ${esc(error.message)} <a class="text-link" href="">${esc(state.messages['web.catalog.retry'] || '↻')}</a>`;
});
