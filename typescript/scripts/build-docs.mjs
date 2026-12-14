// Builds tpwtr.com/docs/ from the Markdown in ../docs: one page for each entry of docs/site.json, and an index.
// A link to a page that isn't published, or to a part between site:skip marks, goes to GitHub. A link to nothing stops the build.
import { Marked } from 'marked';
import { cpSync, existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, posix } from 'node:path';
import { fileURLToPath } from 'node:url';

const repo = fileURLToPath(new URL('../../', import.meta.url));
const demo = `${repo}typescript/browser/demo`;
const origin = 'https://tpwtr.com', github = 'https://github.com/gr-ant/Topwater/blob/main/';
const esc = s => s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
const plain = html => html.replace(/<[^>]*>/g, '');

/** The anchors GitHub gives a file's headings, in order; the pages use the same ones. */
function anchors(markdown) {
  const seen = new Map(), ids = [];
  for (const t of new Marked().lexer(markdown)) {
    if (t.type !== 'heading') continue;
    const id = t.text.replace(/\[([^\]]*)\]\([^)]*\)/g, '$1').toLowerCase().replace(/[^\p{L}\p{N}\s_-]/gu, '').replace(/\s/g, '-');
    const n = seen.get(id) ?? 0;
    seen.set(id, n + 1);
    ids.push(n ? `${id}-${n}` : id);
  }
  return ids;
}
const explicit = markdown => [...markdown.matchAll(/<a id="([^"]+)"/g)].map(m => m[1]);
const published = markdown => markdown.replace(/<!-- site:skip -->[\s\S]*?<!-- \/site:skip -->\n?/g, '');

export function buildDocs(site) {
  const groups = JSON.parse(readFileSync(`${repo}docs/site.json`, 'utf8'));
  const pages = groups.flatMap(g => g.pages);
  for (const p of pages) {
    p.path = `docs/${p.file}`;
    p.full = readFileSync(`${repo}${p.path}`, 'utf8');
    p.markdown = published(p.full);
    if (p.markdown.includes('site:skip')) throw new Error(`${p.path}: a site:skip mark has no partner`);
    p.ids = anchors(p.markdown);
  }
  const byPath = new Map(pages.map(p => [p.path, p]));

  /** Where a link written in the file `from` leads on the site. */
  function href(from, link) {
    if (/^[a-z]+:/i.test(link)) return link;
    const [file, hash] = link.split('#');
    const path = file ? posix.normalize(posix.join(dirname(from.path), file)) : from.path;
    if (!existsSync(`${repo}${path}`)) throw new Error(`${from.path}: the link ${link} leads nowhere`);
    const to = byPath.get(path), tail = hash ? `#${hash}` : '';
    const markdown = path.endsWith('.md') ? readFileSync(`${repo}${path}`, 'utf8') : '';
    if (hash && markdown && ![...anchors(markdown), ...explicit(markdown)].includes(hash)) throw new Error(`${from.path}: ${link}: no such heading`);
    if (path === 'docs/README.md') return '../';
    if (!to || (hash && ![...to.ids, ...explicit(to.markdown)].includes(hash))) return github + path + tail;
    return file ? `../${to.slug}/${tail}` : tail;
  }

  const nav = (up, current) => groups.map(g => `<h2>${esc(g.group)}</h2>\n<ul>${g.pages.map(p =>
    `<li><a href="${up}${p.slug}/"${p === current ? ' aria-current="page"' : ''}>${esc(p.nav)}</a></li>`).join('\n')}</ul>`).join('\n');

  const shell = ({ up, url, title, description, body, current, toc = '' }) => `<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>${esc(title)} | Topwater docs</title>
<meta name="description" content="${esc(description)}">
<link rel="canonical" href="${url}">
<meta property="og:type" content="article">
<meta property="og:site_name" content="Topwater">
<meta property="og:url" content="${url}">
<meta property="og:title" content="${esc(title)}">
<meta property="og:description" content="${esc(description)}">
<meta property="og:image" content="${origin}/share.png">
<meta name="twitter:card" content="summary_large_image">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'self'; style-src 'self'; font-src 'self'; img-src 'self'">
<link rel="icon" href="${up}brand/favicon_32.svg" type="image/svg+xml">
<link rel="icon" href="${up}brand/favicon_32.png" type="image/png">
<link rel="stylesheet" href="${up}style.css">
<link rel="stylesheet" href="${up}docs/docs.css">
<script src="${up}docs/docs.js"></script>
</head>
<body>
<a class="skip" href="#content">Skip to the text</a>
<header>
  <a class="home" href="${up}"><img class="lockup light" src="${up}brand/topwater_lockup.svg" alt="Topwater" width="537" height="160"><img class="lockup dark" src="${up}brand/topwater_lockup_dark.svg" alt="Topwater" width="537" height="160"></a>
  <nav aria-label="Site"><a href="${up}docs/">Docs</a><a href="${up}shell/">Try it</a><a href="https://github.com/gr-ant/Topwater">GitHub</a><button id="theme" type="button" hidden>Theme</button></nav>
</header>
<div class="docs">
<details class="menu"><summary>All pages</summary><nav aria-label="Docs menu">${nav(`${up}docs/`, current)}</nav></details>
<nav class="side" aria-label="Docs">${nav(`${up}docs/`, current)}</nav>
<main id="content">
${body}
</main>
${toc}
</div>
</body>
</html>
`;

  mkdirSync(`${site}/docs`);
  for (const f of ['docs.css', 'docs.js']) cpSync(`${demo}/${f}`, `${site}/docs/${f}`);

  pages.forEach((p, i) => {
    let n = 0, title = '';
    const toc = [];
    const marked = new Marked({
      renderer: {
        heading({ tokens, depth }) {
          const html = this.parser.parseInline(tokens), id = p.ids[n++];
          if (depth === 1) { title = html; return `<h1 id="${id}">${html}</h1>\n`; }
          if (depth === 2) toc.push(`<li><a href="#${id}">${html.replace(/<\/?a\b[^>]*>/g, '')}</a></li>`);
          return `<h${depth} id="${id}">${html} <a class="anchor" href="#${id}" aria-label="Link to this section">#</a></h${depth}>\n`;
        },
        link({ href: to, tokens }) { return `<a href="${esc(href(p, to))}">${this.parser.parseInline(tokens)}</a>`; },
      },
      // the list of sections at the top of a file is the column beside the text here
      hooks: { preprocess: text => text.replace(/(^|\n)(?:- \[[^\n]*\]\(#[^)\n]*\)\n){3,}/, '$1') },
    });
    const html = marked.parse(p.markdown).replace(/<table>/g, '<div class="table" tabindex="0"><table>').replace(/<\/table>/g, '</table></div>').replace(/<pre>/g, '<pre tabindex="0">');
    if (n !== p.ids.length || !title) throw new Error(`${p.path}: headings and anchors don't match`);
    const step = (to, label) => to ? `<a href="../${to.slug}/"><small>${label}</small>${esc(to.nav)}</a>` : '<span></span>';
    mkdirSync(`${site}/docs/${p.slug}`);
    writeFileSync(`${site}/docs/${p.slug}/index.html`, shell({
      up: '../../', url: `${origin}/docs/${p.slug}/`, title: plain(title).replace(/&quot;/g, '"').replace(/&#39;/g, "'").replace(/&amp;/g, '&'), description: p.description, current: p,
      body: `${html}<div class="steps">${step(pages[i - 1], 'Previous')}${step(pages[i + 1], 'Next')}</div>\n<p class="source"><a href="${github}${p.path}">This page on GitHub</a></p>`,
      toc: toc.length > 1 ? `<nav class="toc" aria-label="On this page"><h2>On this page</h2><ul>${toc.join('\n')}</ul></nav>` : '',
    }));
  });

  writeFileSync(`${site}/docs/index.html`, shell({
    up: '../', url: `${origin}/docs/`, title: 'Documentation', current: null,
    description: 'Guides and reference for Topwater, a simulated Linux shell for AI agents in .NET, Python and TypeScript.',
    body: `<h1>Documentation</h1>
<p>Topwater gives an AI agent a bash prompt without giving it a computer. Commands are interpreted inside your application, over files held in memory.</p>
<p>Samples are in C#. The <a href="${github}python/README.md">Python</a> and <a href="${github}typescript/README.md">TypeScript</a> pages show the same calls in those languages. Topwater is in preview: APIs and file formats can change between versions, and features marked experimental are the likeliest to. The <a href="${github}CHANGELOG.md">changelog</a> lists every change. These pages follow the current source code, so they can describe something listed there as unreleased before it reaches the published packages.</p>
${groups.map(g => `<h2>${esc(g.group)}</h2>\n<ul class="cards">${g.pages.map(p => `<li><a href="${p.slug}/">${esc(p.nav)}</a><p>${esc(p.description)}</p></li>`).join('\n')}</ul>`).join('\n')}`,
  }));

  const add = (file, mark, text) => {
    const t = readFileSync(`${site}/${file}`, 'utf8');
    if (!t.includes(mark)) throw new Error(`${file}: no ${mark}`);
    writeFileSync(`${site}/${file}`, t.replace(mark, () => text + mark));
  };
  add('sitemap.xml', '</urlset>', ['', ...pages.map(p => `${p.slug}/`)].map(s => `  <url><loc>${origin}/docs/${s}</loc></url>\n`).join(''));
  add('llms.txt', '## Background', `## Documentation\n\n${pages.map(p => `- [${p.nav}](${origin}/docs/${p.slug}/): ${p.description}`).join('\n')}\n\n`);
}
