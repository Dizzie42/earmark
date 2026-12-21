// Injected into every page of the library view. On Audible pages it hides the store header/footer
// (toggle "Audible header" in the sidebar), darkens the page ("Dark pages") and remembers which book was launched, so the
// now-playing bar has a title and cover even before the player reports them.
(() => {
  if (window.top !== window) return;
  if (!/(^|\.)audible\./i.test(location.hostname)) return;

  // Dark pages: invert the page and turn pictures back, so covers keep their real colors.
  const css = `
html.earmark-dark { filter: invert(.93) hue-rotate(180deg); background: #fff !important; }
html.earmark-dark img, html.earmark-dark video, html.earmark-dark canvas, html.earmark-dark iframe { filter: invert(1) hue-rotate(180deg); }
::-webkit-scrollbar { width: 12px; height: 12px; }
::-webkit-scrollbar-thumb { background: rgba(128,128,128,.45); border-radius: 6px; border: 3px solid transparent; background-clip: content-box; }
::-webkit-scrollbar-track { background: transparent; }`;

  const whenRoot = fn => {
    if (document.documentElement) return fn();
    new MutationObserver((_, o) => {
      if (document.documentElement) { o.disconnect(); fn(); }
    }).observe(document, { childList: true });
  };

  whenRoot(() => {
    const style = document.createElement('style');
    style.id = 'earmark-skin';
    style.textContent = css;
    document.documentElement.appendChild(style);
  });

  const bigCover = src => src ? src.replace(/\._[A-Za-z0-9_,]+_\./, '._SL500_.') : src;

  // When a Listen/Play control is clicked, find that row's cover image and report title + cover.
  document.addEventListener('click', ev => {
    const control = ev.target && ev.target.closest && ev.target.closest('a,button,[role="button"],adbl-button');
    if (!control) return;
    const label = `${control.textContent || ''} ${control.getAttribute('aria-label') || ''}`;
    if (!/listen|play/i.test(label)) return;

    let img = null;
    for (let el = control, i = 0; el && i < 12 && !img; el = el.parentElement, i++)
      img = el.querySelector && el.querySelector('img[src*="media-amazon"], img[src*="images-amazon"]');
    if (!img) return;

    // Cover alt text reads "Title By Author".
    const [title, author] = (img.alt || '').trim().split(/\s+By\s+/);
    try {
      window.chrome.webview.postMessage({ type: 'launch', title: title || null, author: author || null, cover: bigCover(img.src) });
    } catch (_) { }
  }, true);
})();
