// A SharePoint list item as the .NET connector shows it (docs/connectors/graph.md): one file per item, its columns as
// front matter, `Name: JSON value` a line. The pretend site writes these and the page reads them back.
export type Fields = Record<string, string | number | null>;

/** Columns SharePoint sets itself. */
export const READ_ONLY = ['Created By', 'ID'];

export function renderItem(fields: Fields): string {
  return `---\n${Object.keys(fields).sort().map(k => `${k}: ${JSON.stringify(fields[k])}\n`).join('')}# read-only: ${READ_ONLY.join(', ')}\n---\n`;
}

/** The columns in an item's text, or null when it holds anything else. A value may be JSON or plain text. */
export function parseItem(text: string): Map<string, unknown> | null {
  const found = new Map<string, unknown>(), lines = text.split(/\r?\n/);
  if (!text.trim()) return found; // a new, empty file
  const end = lines.indexOf('---', 1);
  if (lines[0] !== '---' || end < 0 || lines.slice(end + 1).some(l => l.trim())) return null;
  for (const line of lines.slice(1, end)) {
    if (!line.trim() || line.startsWith('#')) continue;
    const colon = line.indexOf(':');
    if (colon < 1) return null;
    const value = line.slice(colon + 1).trim();
    let parsed: unknown = value || null;
    try { parsed = JSON.parse(value); } catch { /* plain text */ }
    found.set(line.slice(0, colon).trim(), parsed);
  }
  return found;
}
