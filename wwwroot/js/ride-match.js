// Size each native scrolling list to its first three cards, including wrapped text.
document.querySelectorAll('[data-driver-options]').forEach(list => {
    const cards = [...list.children];
    function size() {
        if (cards.length <= 3) return;
        const style = getComputedStyle(list);
        const gap = parseFloat(style.rowGap) || 0;
        const padding = (parseFloat(style.paddingTop) || 0) + (parseFloat(style.paddingBottom) || 0);
        const height = Math.ceil(cards.slice(0, 3).reduce((sum, card) => sum + card.getBoundingClientRect().height, 0) + gap * 2 + padding);
        if (list.style.maxHeight !== `${height}px`) list.style.maxHeight = `${height}px`;
    }
    size();
    if (window.ResizeObserver) {
        const observer = new ResizeObserver(() => requestAnimationFrame(size));
        cards.slice(0, 3).forEach(card => observer.observe(card));
    } else window.addEventListener('resize', size);
});
