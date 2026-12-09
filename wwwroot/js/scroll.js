/* Natural page scroll: reveal sections as they enter, respect reduced motion. */
(() => {
  'use strict';
  const selector = '[data-scroll-reveal]';
  const auto = '.legal-section, .help-side, .legal-toc, .legal-summary, .legal-card > .legal-lead';
  document.querySelectorAll(auto).forEach(node => {
    if (!node.hasAttribute('data-scroll-reveal')) node.setAttribute('data-scroll-reveal', '');
  });

  if (window.matchMedia('(prefers-reduced-motion: reduce)').matches) {
    document.querySelectorAll(selector).forEach(node => node.classList.add('is-in'));
    return;
  }

  const nodes = [...document.querySelectorAll(selector)];
  if (!nodes.length || !('IntersectionObserver' in window)) {
    nodes.forEach(node => node.classList.add('is-in'));
    return;
  }

  const reveal = (node) => {
    if (node.classList.contains('is-in')) return;
    node.classList.add('is-in');
    node.querySelectorAll('.leaflet-container').forEach(() => {
      window.dispatchEvent(new Event('resize'));
    });
  };

  const io = new IntersectionObserver((entries) => {
    for (const entry of entries) {
      if (!entry.isIntersecting) continue;
      reveal(entry.target);
      io.unobserve(entry.target);
    }
  }, { rootMargin: '0px 0px -2% 0px', threshold: 0.02 });

  requestAnimationFrame(() => {
    nodes.forEach(node => {
      const rect = node.getBoundingClientRect();
      if (rect.top < window.innerHeight * 0.98 && rect.bottom > 40) {
        reveal(node);
        return;
      }
      io.observe(node);
    });
  });
})();
