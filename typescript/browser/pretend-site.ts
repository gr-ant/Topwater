// A made-up SharePoint site for the landing page: one document library and one list, kept in memory. What it refuses, and
// how it says so, follows the .NET package's SharePoint connector (GraphSource), so the page shows how the real one acts.
import { MemorySource, MountSourceError } from '../src/index.js';
import { parseItem, READ_ONLY, renderItem, type Fields } from './list-item.js';

const LIBRARY = 'Documents';
const CHOICES = ['Not started', 'In progress', 'Blocked', 'Done'];
const decoder = new TextDecoder(), encoder = new TextEncoder();

export class PretendSite extends MemorySource {
  /** Which library or list a path is in, and whether it is that library or list itself. */
  private at(path: string) {
    const parts = path.split('/').slice(1);
    return { list: parts[0] !== LIBRARY, top: parts.length === 1, name: parts[parts.length - 1], known: this.items.has('/' + parts[0]) };
  }

  override async write(path: string, data: Uint8Array, expected: string | null) {
    const { list, top, known } = this.at(path);
    if (top || !known) throw new MountSourceError(`${path}: a site holds libraries, lists and subsites; put files in a library`);
    if (!list) return super.write(path, data, expected);
    this.itemName(path);
    return super.write(path, encoder.encode(renderItem(this.columns(path, decoder.decode(data)))), expected);
  }

  override async mkdir(path: string) {
    const { list, top } = this.at(path);
    if (top) throw new MountSourceError(`${path}: new libraries, lists and sites aren't created from here; create them in SharePoint`);
    if (list) throw new MountSourceError(`${path}: a list holds items, not folders`);
    return super.mkdir(path);
  }

  override async rename(path: string, to: string, expected: string | null) {
    const from = this.at(path), target = this.at(to);
    if (from.top || target.top) throw new MountSourceError(`${path}: libraries, lists and sites aren't renamed or moved from here; do it in SharePoint`);
    if (from.list !== target.list) throw new MountSourceError(`${path}: ${from.list ? 'a list item can only move to a list' : 'files and folders can only move to a library'}`);
    if (target.list) this.itemName(to);
    return super.rename(path, to, expected);
  }

  override async delete(path: string, expected: string | null) {
    if (this.at(path).top) throw new MountSourceError(`${path}: libraries, lists and sites aren't deleted from here; do it in SharePoint`);
    return super.delete(path, expected);
  }

  private itemName(path: string) {
    if (!path.endsWith('.md')) throw new MountSourceError(`${path}: a list holds items, one .md file each`);
  }

  /** The item's columns after `text` is written to it; a column it doesn't mention keeps its value. */
  private columns(path: string, text: string): Fields {
    const given = parseItem(text), now = this.items.get(path)?.[0];
    if (!given) throw new MountSourceError(`${path}: a list item holds only its columns, as front matter between --- lines`);
    const old = now && parseItem(decoder.decode(now)) as Map<string, string | number | null> | null;
    const fields: Fields = old ? Object.fromEntries(old) : { Budget: null, 'Created By': 'You', DueDate: null, ID: ++this.lastId, Owner: null, Status: CHOICES[0] };
    for (const [name, value] of given) {
      if (!(name in fields)) throw new MountSourceError(`${path}: no column ${name} in this list`);
      if (READ_ONLY.includes(name)) {
        if (old && value !== fields[name]) throw new MountSourceError(`${path}: ${name} can't be changed (set by SharePoint)`);
        continue; // in a new item, as `cp` makes one, SharePoint sets its own
      }
      const expected = value === null ? '' : name === 'Status' ? CHOICES.includes(value as string) ? '' : `one of ${CHOICES.join(', ')}`
        : name === 'Budget' ? typeof value === 'number' ? '' : 'a number'
        : name === 'DueDate' ? /^\d{4}-\d\d-\d\d$/.test(String(value)) && !Number.isNaN(Date.parse(String(value))) ? '' : 'a date ("2026-12-10")'
        : typeof value === 'object' || typeof value === 'boolean' ? 'text' : '';
      if (expected) throw new MountSourceError(`${path}: ${name}: expected ${expected}`);
      fields[name] = name === 'Owner' && value !== null ? String(value) : value as string | number | null;
    }
    return fields;
  }

  /** Counts up from the highest ID the site starts with. */
  private lastId = Math.max(0, ...Object.entries(this.tree()).map(([p, data]) => data && this.at(p).list ? Number(parseItem(decoder.decode(data))?.get('ID')) || 0 : 0));
}
