// The landing page's sky: the real sky over the visitor, looking north, with the horizon on the lake's surface.
// Stars are the 1,630 of the Yale Bright Star Catalogue (BSC5, J2000) down to magnitude 5, brightest first, 3 bytes each:
// right ascension 11 bits, declination 10 bits, colour 3 bits (0 reddest .. 7 bluest). A star's place in the list gives its
// magnitude (MARKS). Packed from the Open Waters game's copy of the catalogue, whose sky maths this follows.
const DATA = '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';
const MARKS = [1, 4, 15, 48, 174, 513, 1630]; // how many stars are at least as bright as magnitude -1, 0, 1 .. 5
// city, latitude, longitude of the busiest time zones (tzdata's zone.tab)
const ZONES = 'Los_Angeles 34 -118,Denver 40 -105,Phoenix 33 -112,Chicago 42 -88,New_York 41 -74,Toronto 44 -79,Vancouver 49 -123,Halifax 45 -64,Anchorage 61 -150,Honolulu 21 -158,Mexico_City 19 -99,Bogota 5 -74,Lima -12 -77,Caracas 10 -67,Santiago -33 -71,Buenos_Aires -35 -58,Sao_Paulo -24 -47,London 52 0,Dublin 53 -6,Lisbon 39 -9,Madrid 40 -4,Paris 49 2,Brussels 51 4,Berlin 52 13,Zurich 47 9,Rome 42 12,Vienna 48 16,Prague 50 14,Warsaw 52 21,Budapest 48 19,Athens 38 24,Bucharest 44 26,Kiev 50 31,Kyiv 50 31,Helsinki 60 25,Stockholm 59 18,Oslo 60 11,Copenhagen 56 13,Amsterdam 52 5,Istanbul 41 29,Moscow 56 38,Cairo 30 31,Lagos 6 3,Nairobi -1 37,Johannesburg -26 28,Casablanca 34 -8,Jerusalem 32 35,Riyadh 25 47,Dubai 25 55,Tehran 36 51,Karachi 25 67,Kolkata 23 88,Calcutta 23 88,Dhaka 24 90,Bangkok 14 101,Jakarta -6 107,Ho_Chi_Minh 11 107,Saigon 11 107,Singapore 1 104,Manila 15 121,Hong_Kong 22 114,Shanghai 31 121,Taipei 25 122,Seoul 38 127,Tokyo 36 140,Perth -32 116,Adelaide -35 139,Brisbane -27 153,Sydney -34 151,Melbourne -38 145,Auckland -37 175';
const RAD = Math.PI / 180;

export interface Star { ra: number; dec: number; mag: number; colour: number }
export interface Place { lat: number; lon: number; name: string }

export function stars(): Star[] {
  const b = Uint8Array.from(atob(DATA), c => c.charCodeAt(0));
  return Array.from({ length: b.length / 3 }, (_, i) => {
    const v = b[i * 3] << 16 | b[i * 3 + 1] << 8 | b[i * 3 + 2], k = MARKS.findIndex(n => i < n), from = k ? MARKS[k - 1] : 0;
    return { ra: (v >> 13) / 2048 * 2 * Math.PI, dec: ((v >> 3 & 1023) / 1023 - 0.5) * Math.PI, mag: k - 2 + (i + 1 - from) / (MARKS[k] - from), colour: v & 7 };
  });
}

/** Where the browser's time zone says the visitor is: good to a city or a region, with nothing asked. */
export function placeFromZone(zone: string, now = new Date()): Place {
  const city = zone.split('/').pop()!, known = ZONES.split(',').map(z => z.split(' ')).find(z => z[0] === city);
  if (known) return { lat: +known[1], lon: +known[2], name: `around ${city.replace(/_/g, ' ')}` };
  // shortcut: any other zone gets its continent's middle latitude and its clock's longitude; add the city to ZONES for better
  const south = /^(Australia|Antarctica|Indian)/.test(zone), lat = south ? -30 : /^Europe/.test(zone) ? 48 : /^Africa/.test(zone) ? 5 : /^Pacific/.test(zone) ? -15 : 35;
  return { lat, lon: -now.getTimezoneOffset() / 4, name: 'your time zone' };
}

/** Local sidereal time (radians). */
export const sidereal = (t: number, lon: number) => (280.46062 + 360.98564737 * (t / 86_400_000 - 10957.5) + lon) % 360 * RAD;

/** Altitude and azimuth (radians, azimuth from north through east) of a place on the star map. */
export function altAz(ra: number, dec: number, lat: number, lst: number): [number, number] {
  const h = lst - ra, p = lat * RAD, up = Math.sin(dec) * Math.sin(p) + Math.cos(dec) * Math.cos(h) * Math.cos(p);
  return [Math.asin(Math.min(1, Math.max(-1, up))), Math.atan2(-Math.cos(dec) * Math.sin(h), Math.sin(dec) * Math.cos(p) - Math.cos(dec) * Math.cos(h) * Math.sin(p))];
}

/** The sun's altitude and azimuth (radians). */
export function sun(t: number, { lat, lon }: Place): [number, number] {
  const n = t / 86_400_000 - 10957.5, g = (357.528 + 0.9856003 * n) * RAD, l = (280.46 + 0.9856474 * n + 1.915 * Math.sin(g) + 0.02 * Math.sin(2 * g)) * RAD, e = 23.44 * RAD;
  return altAz(Math.atan2(Math.cos(e) * Math.sin(l), Math.cos(l)), Math.asin(Math.sin(e) * Math.sin(l)), lat, sidereal(t, lon));
}

/** When to show the sky for: now if it is night (or day) as asked, else the next time it will be. Now, too, in a polar summer or winter, when it never is. */
export function skyTime(now: number, place: Place, night: boolean): number {
  const is = (t: number, dark: number, light: number) => { const a = sun(t, place)[0] / RAD; return night ? a < dark : a > light; };
  if (is(now, -6, 0)) return now;
  for (let t = now; t < now + 86_400_000; t += 300_000) if (is(t, -14, 8)) return t;
  return now;
}

const SCALE = 520; // pixels per radian at the horizon: stereographic, so constellations keep their shape; 75 degrees up is 800 px
const COLOURS = ['#ffb070', '#ffc490', '#ffd6ae', '#ffe6cf', '#fff6ee', '#eaf0ff', '#d0dfff', '#b4ccff'];
let list: Star[] | undefined, shore: { key: string; still: HTMLCanvasElement } | undefined;

/** Where a direction lands in the canvas, or undefined when it is out of view. */
function project([alt, az]: [number, number], width: number, height: number, margin: number): [number, number] | undefined {
  const ahead = Math.cos(alt) * Math.cos(az), k = 2 * SCALE / (1 + ahead);
  const x = width / 2 + k * Math.cos(alt) * Math.sin(az), y = height - k * Math.sin(alt);
  return alt < 0 || ahead < -0.2 || x < -margin || x > width + margin || y < -margin ? undefined : [x, y];
}

/** Where the sun is for someone looking at the canvas. */
export function sunNote(width: number, height: number, t: number, place: Place): string {
  const at = sun(t, place);
  return at[0] < 0 ? 'down' : project(at, width, height, 0) ? 'in view' : Math.cos(at[1]) < 0 ? 'behind you' : 'just out of view';
}

/** Draws the sky into the canvas, horizon at its bottom edge and north in the middle: stars by night, the sun by day when it is in view. */
export function drawSky(canvas: HTMLCanvasElement, width: number, height: number, night: boolean, t: number, place: Place) {
  const dpr = Math.min(2, devicePixelRatio || 1), c = canvas.getContext('2d')!;
  const w = Math.round(width * dpr), h = Math.round(height * dpr);
  if (canvas.width !== w || canvas.height !== h) {
    canvas.width = w; canvas.height = h;
    canvas.style.width = `${width}px`; canvas.style.height = `${height}px`;
  }
  c.setTransform(dpr, 0, 0, dpr, 0, 0);
  const at = sun(t, place), high = at[0] / RAD, part = (v: number) => Math.min(1, Math.max(0, v));
  const g = c.createLinearGradient(0, 0, 0, height);
  if (night) {
    const dusk = part((high + 18) / 12); // 1 as the first stars show, 0 in full night
    g.addColorStop(0, '#0b0e15'); g.addColorStop(0.6, '#0c1422'); g.addColorStop(1, `rgb(${18 + 40 * dusk}, ${32 + 22 * dusk}, ${52 + 14 * dusk})`);
    c.fillStyle = g; c.fillRect(0, 0, width, height);
    const lst = sidereal(t, place.lon);
    for (const s of list ??= stars()) {
      const xy = project(altAz(s.ra, s.dec, place.lat, lst), width, height, 3);
      if (!xy) continue;
      c.globalAlpha = Math.min(1, 1.05 - s.mag * 0.14) * (1 - 0.5 * dusk * part(s.mag / 5));
      c.fillStyle = COLOURS[s.colour];
      c.beginPath(); c.arc(...xy, Math.max(0.7, 2.9 - s.mag * 0.48), 0, 2 * Math.PI); c.fill();
    }
  } else {
    const low = 1 - part(high / 12); // 1 at sunrise and sunset, when the horizon warms
    g.addColorStop(0, '#b3dbf7'); g.addColorStop(0.6, '#d3eafa'); g.addColorStop(1, `rgb(${238 + 17 * low}, ${247 - 17 * low}, ${253 - 51 * low})`);
    c.fillStyle = g; c.fillRect(0, 0, width, height);
    const xy = project(at, width, height, 160);
    if (xy) {
      const glow = c.createRadialGradient(...xy, 10, ...xy, 160);
      glow.addColorStop(0, 'rgba(255, 246, 205, .95)'); glow.addColorStop(1, 'rgba(255, 246, 205, 0)');
      c.fillStyle = glow; c.fillRect(xy[0] - 160, xy[1] - 160, 320, 320);
      c.fillStyle = '#ffd75e'; c.beginPath(); c.arc(...xy, 20, 0, 2 * Math.PI); c.fill();
    }
  }
  c.globalAlpha = 1;
  // the far shore stands still, so it is drawn once and copied
  const key = [w, h, dpr, night].join();
  if (shore?.key !== key) {
    const still = document.createElement('canvas'), s = still.getContext('2d')!;
    still.width = w; still.height = h;
    s.scale(dpr, dpr);
    // two rows of conifers, the one behind taller on its hills and paler in the haze
    forest(s, width, height, 46, 36, 10, night ? '#14242d' : '#a5c8c6');
    forest(s, width, height, 20, 58, 15, night ? '#0a161b' : '#5d8f80');
    shore = { key, still };
  }
  c.drawImage(shore.still, 0, 0, width, height);
}

/** One row of conifers across the canvas: the same trees every time, standing on low hills. */
function forest(c: CanvasRenderingContext2D, width: number, height: number, hill: number, tree: number, gap: number, colour: string) {
  let seed = hill;
  const rnd = () => (seed = seed * 16807 % 2147483647) / 2147483647;
  const ground = (x: number) => height - hill * (0.62 + 0.25 * Math.sin(x / 170 + hill) + 0.13 * Math.sin(x / 61));
  c.fillStyle = colour; c.beginPath(); c.moveTo(0, height);
  for (let x = 0; x <= width + 10; x += 10) c.lineTo(x, ground(x));
  c.lineTo(width + 10, height); c.fill();
  for (let x = -5; x < width + 10; x += gap * (0.5 + rnd())) {
    const h = tree * (0.55 + 0.65 * rnd()), w = h * 0.2, y = ground(x) + 2;
    c.beginPath(); c.moveTo(x, y - h);
    for (const side of [1, -1]) for (const k of side > 0 ? [1, 2, 3, 4, 5] : [5, 4, 3, 2, 1]) { // five tiers of branches, down one side and up the other
      const tip = [x + side * w * k / 5 * 1.1, y - h * (1 - k / 5)], notch = [x + side * w * k / 5 * 0.6, y - h * (1 - k / 5) - 2];
      for (const [px, py] of side > 0 ? [tip, notch] : [notch, tip]) c.lineTo(px, py);
    }
    c.fill();
  }
}
