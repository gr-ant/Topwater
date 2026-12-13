// The landing page's sky (browser/sky.ts) against places and times known from an almanac.
import { describe, expect, it } from 'vitest';
import { altAz, placeFromZone, sidereal, skyTime, stars, sun, sunNote } from '../browser/sky.js';

const deg = (r: number) => r * 180 / Math.PI;
const sunAltitude = (t: number, place: { lat: number; lon: number; name: string }) => deg(sun(t, place)[0]);
const chicago = placeFromZone('America/Chicago');

describe('sky', () => {
  it('unpacks the catalogue', () => {
    const s = stars();
    expect(s.length).toBe(1630);
    expect(deg(s[0].ra) / 15).toBeCloseTo(6.75, 1); // Sirius
    expect(deg(s[0].dec)).toBeCloseTo(-16.7, 0);
    expect(s[0].mag).toBeCloseTo(-1, 0);
    expect(s.at(-1)!.mag).toBe(5);
  });
  it('puts Polaris due north, as high as the latitude', () => {
    const polaris = stars().find(s => deg(s.dec) > 89)!;
    expect(polaris.mag).toBeCloseTo(2, 0);
    const [alt, az] = altAz(polaris.ra, polaris.dec, chicago.lat, 1.7);
    expect(Math.abs(deg(alt) - 42)).toBeLessThan(1);
    expect(Math.abs(deg(az))).toBeLessThan(1.5);
  });
  it('has east on the right of north: a star rises in the east', () => {
    const [, az] = altAz(1, 0, 40, 1 - Math.PI / 2);
    expect(deg(az)).toBeCloseTo(90, 5);
  });
  it('keeps sidereal time', () => {
    expect(((deg(sidereal(Date.UTC(2000, 0, 1, 12), 0)) / 15) + 24) % 24).toBeCloseTo(18.697, 2); // Greenwich, J2000
  });
  it('knows where the sun is', () => {
    const greenwich = { lat: 51.5, lon: 0, name: '' };
    expect(sunAltitude(Date.UTC(2026, 5, 21, 12), greenwich)).toBeCloseTo(61.9, 0);
    expect(sunAltitude(Date.UTC(2026, 11, 21, 12), greenwich)).toBeCloseTo(15.1, 0);
  });
  it('shows now at night, the coming night by day, and now when the sun never sets', () => {
    const night = Date.UTC(2026, 11, 14, 5), day = Date.UTC(2026, 11, 14, 18), polar = { lat: 78, lon: 15, name: '' };
    expect(skyTime(night, chicago, true)).toBe(night);
    const t = skyTime(day, chicago, true);
    expect(t).toBeGreaterThan(day);
    expect(sunAltitude(t, chicago)).toBeLessThan(-14);
    const summer = Date.UTC(2026, 5, 21);
    expect(skyTime(summer, polar, true)).toBe(summer);
  });
  it('shows now by day, the coming morning at night', () => {
    const night = Date.UTC(2026, 11, 14, 5), day = Date.UTC(2026, 11, 14, 18);
    expect(skyTime(day, chicago, false)).toBe(day);
    const t = skyTime(night, chicago, false);
    expect(t).toBeGreaterThan(night);
    expect(sunAltitude(t, chicago)).toBeGreaterThan(8);
  });
  it('has the sun behind you at noon in Chicago, and in view in the north in Sydney', () => {
    expect(sunNote(1440, 890, Date.UTC(2026, 11, 14, 18), chicago)).toBe('behind you');
    expect(sunNote(1440, 890, Date.UTC(2026, 5, 21, 2), placeFromZone('Australia/Sydney'))).toBe('in view');
  });
  it('falls back for a zone it has no city for', () => {
    expect(placeFromZone('Europe/Vilnius').lat).toBe(48);
    expect(placeFromZone('Australia/Sydney').lat).toBe(-34);
  });
});
