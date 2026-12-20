export function measureTopbarOffset(header: HTMLElement | undefined): number {
  return header ? Math.ceil(header.getBoundingClientRect().height) + 12 : 0;
}

export function observeStickyOffset(header: HTMLElement | undefined): () => void {
  const apply = () => {
    const px = measureTopbarOffset(header);
    document.documentElement.style.setProperty('--sk-sticky-offset', px ? `${px}px` : '');
  };
  apply();
  if (!header || typeof ResizeObserver === 'undefined') return () => undefined;
  const observer = new ResizeObserver(apply);
  observer.observe(header);
  return () => observer.disconnect();
}
