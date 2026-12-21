/**
 * Reads .import's input one record at a time: CSV (commas, double quotes around a field that holds commas, quotes or line
 * breaks, a CR before the line feed dropped), or text split by separators. At most `maxFields` fields of a record are
 * kept and the rest only counted, so one huge record costs nothing.
 */
export class RecordReader {
  private pos = 0;
  private nextLine = 1;
  maxFields = Infinity;
  /** How many fields the record has, kept or not. */
  count = 0;
  fields: string[] = [];
  /** The line the record started on. */
  line = 0;

  constructor(private readonly text: string, private readonly csv: boolean, private readonly columnSeparator: string, private readonly rowSeparator: string, private readonly checkTime: () => void) {}

  next(): boolean {
    this.checkTime();
    this.fields = [];
    this.count = 0;
    if (this.pos >= this.text.length) return false;
    this.line = this.nextLine;
    if (this.csv) this.readCsv(); else this.readPlain();
    return true;
  }

  private add(start: number, end: number): void {
    if (this.fields.length < this.maxFields) this.fields.push(this.text.slice(start, end));
    if ((++this.count & 0xffff) === 0) this.checkTime();
  }

  private readPlain(): void {
    const { text, columnSeparator: sep, rowSeparator } = this, found = text.indexOf(rowSeparator, this.pos), stop = found < 0 ? text.length : found;
    // one search per separator in the record: the next one after it is not looked for past the record's end more than once
    let start = this.pos;
    for (let at = sep ? text.indexOf(sep, start) : -1; at >= 0 && at + sep.length <= stop; at = text.indexOf(sep, start)) { this.add(start, at); start = at + sep.length; }
    this.add(start, stop);
    this.pos = found < 0 ? text.length : found + rowSeparator.length;
    this.nextLine++;
  }

  private readCsv(): void {
    const { text } = this, n = text.length;
    for (let i = this.pos; ;) {
      if (text[i] === '"') {
        const start = ++i;
        let doubled = false;
        for (; i < n; i++) {
          if (text[i] === '\n') this.nextLine++;
          else if (text[i] === '"') { if (text[i + 1] !== '"') break; doubled = true; i++; }
        }
        this.add(start, i);
        if (doubled && this.fields.length === this.count) this.fields.push(this.fields.pop()!.replaceAll('""', '"'));
        while (i < n && text[i] !== ',' && text[i] !== '\n') i++; // the closing quote, and anything up to the next separator
      } else {
        const start = i;
        while (i < n && text[i] !== ',' && text[i] !== '\n') i++;
        this.add(start, i < n && i > start && text[i - 1] === '\r' ? i - 1 : i);
      }
      if (text[i] === ',') { i++; continue; }
      if (i < n) { i++; this.nextLine++; }
      this.pos = i;
      return;
    }
  }
}
