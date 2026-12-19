(function () {
  const canvases = {
    'sankrav-default': { light: '#f4f7f6', dark: '#0c1213' },
    terracotta: { light: '#f7f7f5', dark: '#0f1115' },
    'indigo-ink': { light: '#f1f2f7', dark: '#1a1b29' },
    cobalt: { light: '#edf2fc', dark: '#10192b' },
    graphite: { light: '#eaecef', dark: '#121315' },
  };

  function readStorage(key) {
    try {
      return window.localStorage.getItem(key);
    } catch {
      return null;
    }
  }

  function resolveMode(preference) {
    if (preference === 'light' || preference === 'dark') {
      return preference;
    }
    const systemDark = typeof window.matchMedia === 'function'
      && window.matchMedia('(prefers-color-scheme: dark)').matches;
    return systemDark ? 'dark' : 'light';
  }

  const savedPalette = readStorage('sankrav.messages.palette.v1');
  const palette = Object.hasOwn(canvases, savedPalette) ? savedPalette : 'sankrav-default';
  const mode = resolveMode(readStorage('sankrav.theme.v1'));
  const canvas = canvases[palette][mode];

  const root = document.documentElement;
  root.dataset.theme = mode;
  root.dataset.palette = palette;
  root.classList.toggle('dark', mode === 'dark');
  root.style.colorScheme = mode;
  root.style.setProperty('--sk-startup-canvas', canvas);
  const meta = document.querySelector('meta[name="theme-color"]:not([media])');
  if (meta) {
    meta.content = canvas;
  }
})();
