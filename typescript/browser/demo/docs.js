// The theme chosen on the other pages applies here too.
const root = document.documentElement, themes = ['auto', 'light', 'dark'];
let theme = 'auto';
try { theme = localStorage.getItem('theme') ?? 'auto'; } catch { /* storage is off: follow the system */ }
const apply = () => { if (theme === 'auto') root.removeAttribute('data-theme'); else root.dataset.theme = theme; };
apply();
addEventListener('DOMContentLoaded', () => {
  const button = document.getElementById('theme');
  const label = () => { button.textContent = `Theme: ${theme}`; };
  button.hidden = false;
  label();
  button.addEventListener('click', () => {
    theme = themes[(themes.indexOf(theme) + 1) % 3];
    apply();
    label();
    try { localStorage.setItem('theme', theme); } catch { /* the choice just won't last */ }
  });
});
