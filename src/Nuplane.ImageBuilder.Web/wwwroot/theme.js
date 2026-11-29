(() => {
  const key = 'nuplane-workbench-theme';
  const system = window.matchMedia('(prefers-color-scheme: dark)');
  const root = document.documentElement;
  let saved;
  let control;

  try {
    saved = localStorage.getItem(key);
  } catch {
    // The switch still works for the current page when storage is unavailable.
  }

  function apply() {
    const dark = saved === 'dark' || (saved !== 'light' && system.matches);
    root.dataset.theme = dark ? 'dark' : 'light';
    if (control) {
      control.setAttribute('aria-checked', String(dark));
      control.title = dark ? 'Switch to light mode' : 'Switch to dark mode';
    }
  }

  function bindControl() {
    control = document.getElementById('theme-switch');
    apply();
    control.addEventListener('click', () => {
      saved = root.dataset.theme === 'dark' ? 'light' : 'dark';
      try {
        localStorage.setItem(key, saved);
      } catch {
        // Keep the chosen theme in memory for this page.
      }
      apply();
    });
  }

  apply();
  system.addEventListener('change', apply);
  if (document.readyState === 'loading')
    document.addEventListener('DOMContentLoaded', bindControl, { once: true });
  else
    bindControl();
})();
