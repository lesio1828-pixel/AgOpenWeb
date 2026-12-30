// Geoportal WKT geometry parsing and geodesic area calculation (EPSG:4326).
// Kept independent of the UI so the exact production implementation can be tested in Node.
(() => {
  function splitPolygonComponents(wkt) {
    if (typeof wkt !== 'string') return [];
    const value = wkt.trim();
    const open = value.indexOf('(');
    if (open < 0) return [];
    const kind = value.slice(0, open).trim().toUpperCase();
    if (kind !== 'POLYGON' && kind !== 'MULTIPOLYGON') return [];

    let depth = 0;
    let geometryClosed = false;
    for (let i = open; i < value.length; i++) {
      const ch = value[i];
      if (ch === '(') {
        if (geometryClosed) return [];
        depth++;
      } else if (ch === ')') {
        depth--;
        if (depth < 0) return [];
        if (depth === 0) {
          if (geometryClosed || i !== value.length - 1) return [];
          geometryClosed = true;
        }
      }
    }
    if (!geometryClosed || depth !== 0) return [];

    if (kind === 'POLYGON') {
      const polygon = value.slice(open);
      const rings = [...polygon.matchAll(/\(([^()]+)\)/g)].length;
      return rings ? [{ wkt: 'POLYGON ' + polygon, rings }] : [];
    }

    const body = value.slice(open + 1, -1);
    const components = [];
    depth = 1;
    let start = -1;
    for (let i = 0; i < body.length; i++) {
      const ch = body[i];
      if (ch === '(') {
        if (depth === 1) start = i;
        depth++;
      } else if (ch === ')') {
        depth--;
        if (depth === 1 && start >= 0) {
          const polygon = body.slice(start, i + 1);
          const rings = [...polygon.matchAll(/\(([^()]+)\)/g)].length;
          if (!rings) return [];
          components.push({ wkt: 'POLYGON ' + polygon, rings });
          start = -1;
        }
      }
    }
    return depth === 1 && components.length ? components : [];
  }

  function ringAreaHa(coordinates) {
    if (typeof coordinates !== 'string') return null;
    const points = coordinates.split(',').map(pair => pair.trim().split(/\s+/).map(Number));
    if (points.length < 4 || points.some(p => p.length < 2 || !Number.isFinite(p[0]) || !Number.isFinite(p[1]))) return null;
    const radius = 6371008.8;
    let sum = 0;
    for (let i = 0; i < points.length - 1; i++) {
      const lon1 = points[i][0] * Math.PI / 180, lat1 = points[i][1] * Math.PI / 180;
      const lon2 = points[i + 1][0] * Math.PI / 180, lat2 = points[i + 1][1] * Math.PI / 180;
      let deltaLon = lon2 - lon1;
      if (deltaLon > Math.PI) deltaLon -= 2 * Math.PI;
      else if (deltaLon < -Math.PI) deltaLon += 2 * Math.PI;
      sum += deltaLon * (2 + Math.sin(lat1) + Math.sin(lat2));
    }
    const area = Math.abs(sum * radius * radius / 2) / 10000;
    return Number.isFinite(area) && area > 0 ? area : null;
  }

  function geometryAreaHa(wkt) {
    const components = splitPolygonComponents(wkt);
    if (!components.length) return null;
    let total = 0;
    for (const component of components) {
      const rings = [...component.wkt.matchAll(/\(([^()]+)\)/g)].map(match => ringAreaHa(match[1]));
      if (!rings.length || rings.some(area => area == null)) return null;
      total += Math.max(0, rings[0] - rings.slice(1).reduce((sum, area) => sum + area, 0));
    }
    return Number.isFinite(total) && total > 0 ? total : null;
  }

  const api = Object.freeze({ splitPolygonComponents, ringAreaHa, geometryAreaHa });
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
  if (typeof globalThis !== 'undefined') globalThis.GeoportalArea = api;
})();
