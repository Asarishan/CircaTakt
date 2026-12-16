// CircaTakt theme effects. Navigation and report state belong to the page.
(() => {
  'use strict';
  const root = document.documentElement;
  const reduced = matchMedia('(prefers-reduced-motion: reduce)');
  const isEndfield = () => root.dataset.skin === 'endfield';
  const lags = [0.025, 0.13, 0, 0.08, 0.035, 0.105];
  const duration = 320, peak = 0.42;
  let active, stopMotion;
  let skinSaveSeq = 0;

  function mechanicalRing({ compact = false } = {}) {
    const filterId = `ef-ring-soft${compact ? '-sm' : ''}`;
    const base = `<g transform="translate(300 300)" stroke="var(--ef-guide)" fill="none" pointer-events="none">
      <defs><filter id="${filterId}"><feGaussianBlur stdDeviation="3"/></filter></defs>
      <g class="ef-orbit-shadow" filter="url(#${filterId})" transform="translate(3 6)" stroke-width="6">
        <circle r="294"/><circle r="312"/>
      </g>
      <circle r="285" opacity=".22"/><circle r="294" stroke-width="10" opacity=".05"/>
      <circle r="303" opacity=".24"/><circle r="322" opacity=".09"/>
    </g>`;

    // pathLength makes each dash and gap a pair of angles, repeated around the dial.
    function rail(radius, start, span, step, width) {
      const circle = `cx="300" cy="300" r="${radius}" pathLength="360" stroke-dasharray="${span} ${step - span}"`;
      return `<g transform="rotate(${start - 90} 300 300)">
        <circle ${circle} class="ef-orbit-glow" stroke-width="${width + 5}"/>
        <circle ${circle} stroke-width="${width}"/>
        <circle ${circle} class="ef-orbit-core" stroke-width="${width * .24}"/>
      </g>`;
    }

    // Live updates replace the SVG. Both layers resume on the same document clock.
    const seconds = performance.now() / 1000;
    function layer(level, direction, period, tracks) {
      const delay = -(seconds % period).toFixed(3);
      return `<div class="dial-orbit-layer dial-orbit-${level}" aria-hidden="true">
        <svg class="dial-orbit-svg" viewBox="0 0 600 600">
          <g class="ef-orbit-spin-${direction}" style="--orbit-period:${period}s;--orbit-delay:${delay}s">${tracks}</g>
        </svg>
      </div>`;
    }
    const index = `<div class="dial-orbit-layer dial-orbit-index" aria-hidden="true"><svg class="dial-orbit-svg" viewBox="0 0 600 600"><g transform="translate(300 300)" fill="none" stroke="var(--ef-edge)" stroke-width="${compact ? 1.8 : 1.6}">${[45,135,225,315].map(a=>`<path transform="rotate(${a})" d="M0 -278l-4 -7h8Z"/>`).join('')}</g></svg></div>`;
    const mid = layer('mid', 'ccw', 52, rail(294, 12, 21, 45, compact ? 4.2 : 3.8));
    const high = layer('high', 'cw', 76, rail(312, 28, 100, 180, compact ? 5.6 : 5.2) + rail(312, 160.5, 15, 180, compact ? 2.5 : 2.2) +
      `<g transform="rotate(129.5 300 300)" stroke="none" fill="var(--ef-edge)">
        <circle cx="300" cy="-12" r="${compact ? 2.8 : 2.5}"/><circle cx="300" cy="612" r="${compact ? 2.8 : 2.5}"/>
      </g>`);
    return { base, layers: index + mid + high };
  }

  // Solve the time axis of cubic-bezier(.18, .72, .26, 1) once per frame.
  function ease(x) {
    if (x <= 0 || x >= 1) return x;
    let lo = 0, hi = 1;
    for (let i = 0; i < 13; i++) {
      const t = (lo + hi) / 2, u = 1 - t;
      if (3 * u * t * (0.18 * u + 0.26 * t) + t ** 3 < x) lo = t;
      else hi = t;
    }
    const t = (lo + hi) / 2, u = 1 - t;
    return 3 * u * t * (0.72 * u + t) + t ** 3;
  }

  function registrationOpacity(p) {
    if (p < 0.18) return p * 2;
    if (p < 0.7) return 0.36 - 0.18 * (p - 0.18) / 0.52;
    return 0.18 * (1 - p) / 0.3;
  }

  function createShutter() {
    const overlay = document.createElement('div');
    overlay.id = 'hud-shutter-overlay';
    overlay.dataset.theme = root.dataset.theme;
    overlay.setAttribute('aria-hidden', 'true');
    overlay.innerHTML = `<svg>
      <defs>
        <pattern id="ef-scan" patternUnits="userSpaceOnUse" width="4" height="4">
          <rect width="4" height="1" fill="var(--ef-guide)" opacity=".065"/>
        </pattern>
        <filter id="ef-trail" x="-150%" y="-40%" width="400%" height="180%"><feGaussianBlur stdDeviation="8 0"/></filter>
      </defs>
      ${lags.map(() => `<g class="ef-blade">
        <path fill="var(--blade)"/><path fill="url(#ef-scan)"/>
        <g stroke="currentColor">
          <path fill="none" stroke-width="14" transform="translate(-9 0)" filter="url(#ef-trail)"/>
          <path fill="none" stroke-width="3"/>
        </g>
      </g>`).join('')}
    </svg>`;
    const strips = [...overlay.querySelectorAll('.ef-blade')].map(el => {
      const [blade, scan, edge] = el.children;
      return { blade, scan, edge };
    });
    document.body.append(overlay);

    function draw(p) {
      const opening = p > peak;
      const progress = ease(opening ? (p - peak) / (1 - peak) : p / peak);
      const height = innerHeight / strips.length;
      const bevel = Math.min(80, height * .44);
      const opacity = registrationOpacity(p);
      strips.forEach(({ blade, scan, edge }, i) => {
        const top = Math.floor(i * height), bottom = Math.ceil((i + 1) * height) + 1;
        const travel = Math.max(0, progress * (1 + lags[i]) - lags[i]);
        const x = travel * (innerWidth + bevel);
        const left = opening ? x : 0, right = opening ? innerWidth + bevel : x;
        const d = `M${left} ${top}H${right}L${right - bevel} ${bottom}H${left - bevel}Z`;
        blade.setAttribute('d', d);
        scan.setAttribute('d', d);
        const line = `M${x} ${top}l${-bevel} ${bottom - top}`;
        edge.firstElementChild.setAttribute('d', line);
        edge.lastElementChild.setAttribute('d', line);
        edge.setAttribute('opacity', opacity);
      });
    }
    return { overlay, draw };
  }

  function animate(el, name, direction, ms) {
    const restart = el?.classList.contains(name);
    stopMotion?.();
    if (!el || reduced.matches || document.hidden) return;
    // Rapid range changes can reuse the same stage before the previous slide ends.
    if (restart) void el.offsetWidth;
    el.style.setProperty('--ef-dir', direction);
    el.style.setProperty('--ef-time', `${ms}ms`);
    el.classList.add(name);
    function cleanup(event) {
      if (event && (event.target !== el || event.animationName !== name)) return;
      clearTimeout(timer);
      el.removeEventListener('animationend', cleanup);
      el.classList.remove(name);
      el.style.removeProperty('--ef-dir');
      el.style.removeProperty('--ef-time');
      stopMotion = null;
    }
    const timer = setTimeout(cleanup, ms + 80);
    el.addEventListener('animationend', cleanup);
    stopMotion = cleanup;
  }

  function rangeIn(stage, direction) {
    if ((!active || !active.apply) && isEndfield()) animate(stage, 'ef-range-in', direction || 1, 220);
  }

  function clearShutter() {
    if (!active) return;
    cancelAnimationFrame(active.frame);
    active.overlay.remove();
    active = null;
  }

  function finishImmediately() {
    const pending = active?.apply;
    clearShutter();
    stopMotion?.();
    pending?.();
  }

  function transition(apply, { force = false, skip = false, direction = 0, key } = {}) {
    if (active?.apply && active.key === key) return;
    // A new tab supersedes a pending tab, but must not discard a skin change.
    if (active && active.force !== force) finishImmediately();
    if (skip && !active?.apply) return;
    const interrupted = !!active;
    clearShutter();
    stopMotion?.();
    if (skip) return;
    if (interrupted || (!force && !isEndfield()) || reduced.matches || document.hidden) {
      return apply();
    }

    const job = active = { ...createShutter(), force, apply, key };
    const start = performance.now();
    const page = () => document.querySelector('.page.active');
    if (direction) animate(page(), 'ef-blur-out', direction, duration * peak);
    function tick(now) {
      if (active !== job) return;
      const p = Math.max(0, (now - start) / duration);
      if (p >= 1) {
        if (job.apply) finishImmediately();
        else clearShutter(); // The incoming page can settle after the blades leave.
        return;
      }
      job.frame = requestAnimationFrame(tick);
      if (job.apply && p >= peak) {
        job.draw(peak);
        job.apply = null;
        stopMotion?.();
        apply();
        if (direction && active === job) animate(page(), 'ef-blur-in', direction, duration * (1 - peak) + 160);
      } else {
        job.draw(p);
      }
    }
    job.frame = requestAnimationFrame(tick);
  }

  document.addEventListener('visibilitychange', () => {
    if (document.hidden) finishImmediately();
  });
  window.addEventListener('blur', finishImmediately);
  reduced.addEventListener('change', () => {
    if (reduced.matches) finishImmediately();
  });
  window.CircaTaktHud = { isEndfield, transition, rangeIn, mechanicalRing, nextSkinSave: () => ++skinSaveSeq, skinSaveSeq: () => skinSaveSeq };
})();
