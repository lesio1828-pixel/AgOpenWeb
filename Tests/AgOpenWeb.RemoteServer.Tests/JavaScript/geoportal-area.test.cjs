// Production Geoportal geometry module tests. Run with: node --test Tests/AgOpenWeb.RemoteServer.Tests/JavaScript/*.test.cjs
const test = require('node:test');
const assert = require('node:assert/strict');
const { geometryAreaHa, splitPolygonComponents } = require('../../../Shared/AgOpenWeb.RemoteServer/wwwroot/js/geoportal-area.js');

const square = '0 0, 0.001 0, 0.001 0.001, 0 0.001, 0 0';
const polygon = 'POLYGON((' + square + '))';
const expectedSquareHa = 1.2364;

test('POLYGON returns geodesic area in hectares', () => {
  const area = geometryAreaHa(polygon);
  assert.ok(area > 1.23 && area < 1.24, `unexpected area: ${area}`);
});

test('MULTIPOLYGON sums disconnected parcel components', () => {
  const second = '0.002 0, 0.003 0, 0.003 0.001, 0.002 0.001, 0.002 0';
  const wkt = 'MULTIPOLYGON(((' + square + ')),((' + second + ')))';
  const area = geometryAreaHa(wkt);
  assert.ok(area > expectedSquareHa * 1.99 && area < expectedSquareHa * 2.01, `unexpected area: ${area}`);
});

test('POLYGON subtracts interior rings (holes)', () => {
  const hole = '0.00025 0.00025, 0.00075 0.00025, 0.00075 0.00075, 0.00025 0.00075, 0.00025 0.00025';
  const area = geometryAreaHa('POLYGON((' + square + '),(' + hole + '))');
  assert.ok(area > expectedSquareHa * 0.74 && area < expectedSquareHa * 0.76, `unexpected area: ${area}`);
});

test('malformed WKT and non-finite coordinates are rejected', () => {
  assert.deepEqual(splitPolygonComponents('POLYGON((0 0, 1 1)'), []);
  assert.equal(geometryAreaHa('LINESTRING(0 0, 1 1)'), null);
  assert.equal(geometryAreaHa('POLYGON((0 0, bad 0, 1 1, 0 0))'), null);
});
