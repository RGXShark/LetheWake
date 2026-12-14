// All symbols are same-origin; no font, external script or network icon service.
export function icon(name, size = 17) {
  if (!/^[a-z0-9-]+$/.test(name)) throw new TypeError('invalid_symbol');
  return `<svg class="icon" width="${Number(size)}" height="${Number(size)}" viewBox="0 0 24 24" aria-hidden="true" focusable="false"><use href="/symbols.svg#${name}"/></svg>`;
}

export function dayMark(kind) {
  const symbol = { issue: 'fail', review: 'review', ok: 'ok' }[kind] || 'unknown';
  return `<span class="mark">${icon('day-' + symbol, 14)}</span>`;
}

// The anchors and responsive breakpoints are shared with the labels in visuals.css.
export function drawFlow(plate) {
  const svg = plate.querySelector('.wires'),
    w = plate.clientWidth,
    h = plate.clientHeight;
  if (!w || !h) return;
  const style = getComputedStyle(plate);
  const pos = (name, max) => Math.round((max * parseFloat(style.getPropertyValue('--' + name))) / 100) + 0.5;
  const sx = pos('sx', w),
    tx = pos('tx', w),
    wx = pos('wx', w),
    ax = pos('ax', w);
  const sy = pos('sy', h),
    ty = pos('ty', h),
    wy = pos('wy', h),
    ay = pos('ay', h);
  const vertical = tx === sx;
  const segment = (d, c = '') => '<path class="' + c + '" d="' + d + '"/>';
  const circle = (x, y, r, c) => '<circle cx="' + x + '" cy="' + y + '" r="' + r + '" class="' + c + '"/>';
  const direction = (x, y, down = false) =>
    segment(
      down
        ? 'M' + (x - 3.5) + ' ' + (y - 5) + ' L' + x + ' ' + y + ' l3.5 -5'
        : 'M' + (x - 5) + ' ' + (y - 3.5) + ' L' + x + ' ' + y + ' l-5 3.5'
    );
  let markup = '';
  if (vertical) {
    markup += segment('M' + sx + ' ' + sy + ' V' + wy);
    markup += direction(sx, ty - 29, true) + direction(sx, wy - 23, true);
    markup += segment(
      'M' + (tx + 7) + ' ' + (ty - 13) + ' l11 -37 H' + (ax - 22) + ' L' + ax + ' ' + (ay - 14),
      'alertpath'
    );
    markup += circle(ax, ay - 14, 2.4, 'dot alertdot');
  } else {
    const mid = sx + (tx - sx) * 0.51;
    markup += segment(
      'M' + sx + ' ' + sy + ' H' + mid + ' l' + (sy - ty) + ' ' + (ty - sy) + ' H' + (tx - 27)
    );
    markup += direction(tx - 28, ty);
    const bend = tx + (wx - tx) * 0.36;
    markup += segment(
      'M' + (tx + 20) + ' ' + ty + ' H' + bend + ' l' + (wy - ty) * 0.88 + ' ' + (wy - ty) + ' H' + (wx - 16)
    );
    markup += direction(wx - 17, wy);
    markup += segment(
      'M' + (tx + 19) + ' ' + (ty - 9) + ' L' + (tx + 19 + 1.82 * (ty - ay - 9)) + ' ' + ay + ' H' + ax,
      'alertpath'
    );
    markup += circle(ax, ay, 2.8, 'dot alertdot');
  }
  markup += circle(sx, sy, vertical ? 10 : 15, 'pin') + circle(sx, sy, vertical ? 4 : 5, 'dot');
  markup +=
    circle(tx, ty, vertical ? 15 : 21, 'halo') +
    circle(tx, ty, vertical ? 9 : 13, 'hub') +
    circle(tx, ty, vertical ? 5 : 7, 'dot alertdot');
  markup += circle(wx, wy, vertical ? 9 : 11, 'pin') + circle(wx, wy, 3.5, 'dot');
  svg.setAttribute('viewBox', '0 0 ' + w + ' ' + h);
  svg.innerHTML = markup;
}

// Each upstream occupies one equal-height row. Branches join once at the target.
export function lineage(count, issues = []) {
  if (!count) return '';
  const branches = Array.from({ length: count }, (_, i) => {
    const y = (100 * (i + 0.5)) / count;
    return `<path class="${issues[i] ? 'issue-line' : ''}" d="M0 ${y} H25 L59 50"/>`;
  });
  return `<svg class="branches" viewBox="0 0 100 100" preserveAspectRatio="none" aria-hidden="true">
    ${branches.join('')}<path d="M59 50 H100" /></svg>`;
}
