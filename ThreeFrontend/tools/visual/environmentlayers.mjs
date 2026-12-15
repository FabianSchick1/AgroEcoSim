import { launch, newPage, collectDiagnostics, sleep, shutdown } from './cdp.mjs';
import { writeFileSync } from 'node:fs';

const [url] = process.argv.slice(2);
const W = +(process.env.W || 960), H = +(process.env.H || 600);
const OUT = process.env.OUT;
const BACKEND = process.env.BACKEND || 'localhost:7315';
const RUN = process.env.RUN !== '0';

const browser = await launch(+(process.env.CDP_PORT || 25413));
let page;
const failures = [];
const check = (name, ok, detail) => {
  console.log(`${ok ? 'ok  ' : 'FAIL'} ${name}${detail !== undefined ? ' ' + JSON.stringify(detail) : ''}`);
  if (!ok) failures.push(name);
};

const ev = async (e, awaitPromise = false) => {
  const r = await page.send('Runtime.evaluate', { expression: e, returnByValue: true, awaitPromise, timeout: 900000 });
  if (r.exceptionDetails) throw new Error(r.exceptionDetails.exception?.description || r.exceptionDetails.text);
  return r.result.value;
};

const shot = async name => {
  const data = Buffer.from(await ev(`(async () => {
    const px = await window.__renderer.renderToPixels(${W}, ${H}, 1, 1, window.__renderer.getCameraPose());
    let s = '', v = new Uint8Array(px.data.buffer || px.data);
    for (let i = 0; i < v.length; i += 0x8000) s += String.fromCharCode.apply(null, v.subarray(i, i + 0x8000));
    return btoa(s); })()`, true), 'base64');
  if (OUT && name) writeFileSync(`${OUT}/${name}.rgba`, data);
  return data;
};

const diff = (a, b) => {
  let n = 0;
  for (let i = 0; i < a.length; i += 4)
    if (Math.max(Math.abs(a[i] - b[i]), Math.abs(a[i + 1] - b[i + 1]), Math.abs(a[i + 2] - b[i + 2])) > 2) ++n;
  return n;
};

const pose = async (position, target) => await ev(`(() => {
    const r = window.__renderer, p = r.getCameraPose();
    r.setCameraPose({ ...p, position: ${JSON.stringify(position)}, target: ${JSON.stringify(target)}, far: Math.max(p.far, 3000) });
    return 'ok'; })()`);

const upload = async (file, kind) => await ev(`(async () => {
    const res = await fetch('/${file}');
    const blob = await res.blob();
    const head = await blob.slice(0, 200).text();
    if (!res.ok || /<html|<!DOCTYPE/i.test(head)) return { ok: false, status: res.status };
    await window.__appstate.uploadEnvironment(new File([blob], '${file}'), '${kind}');
    return { ok: true, status: window.__appstate.environmentStatus.value }; })()`, true);

const layerOf = category => `window.__appstate.layers.value.find(l => l.category === ${category})`;
const TREE = 3, ROAD = 4, SURFACE = 5, TERRAIN = 6;

try {
  page = await newPage(browser.port); await page.ready;
  const logs = collectDiagnostics(page);
  await page.send('Runtime.enable'); await page.send('Log.enable'); await page.send('Page.enable');
  await page.send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 800, deviceScaleFactor: 1, mobile: false });
  const loaded = new Promise(r => page.on(m => { if (m.method === 'Page.loadEventFired') r(); }));
  await page.send('Page.navigate', { url });
  await Promise.race([loaded, sleep(20000)]);
  for (let i = 0; i < 60; ++i) { if (await ev(`!!window.__renderer`)) break; await sleep(1000); }
  await sleep(1500);
  const kind = await ev(`window.__renderer.kind`);
  console.log(`backend: ${kind}`);

  const early = await upload('trees.json', 'trees');
  check('trees before buildings are refused', /buildings first/.test(early.status ?? ''), early);

  for (const tile of ['tile79.gml', 'tile80.gml']) check(`upload ${tile}`, (await upload(tile, 'buildings')).ok);
  const trees = await upload('trees.json', 'trees');
  check('trees uploaded', trees.ok && /objects/.test(trees.status), trees);
  await sleep(500);
  const before = await ev(`(() => { const l = ${layerOf(TREE)}; return { objects: l.objects.length, ground: l.ground.length, report: l.report.value }; })()`);
  check('trees stand on building plinths without terrain', before.report?.onBuildings === before.objects && before.report?.onTerrain === 0, before);

  const terrain = await upload('terrain.dxf', 'terrain');
  check('terrain uploaded', terrain.ok && /objects/.test(terrain.status), terrain);
  await sleep(1500);
  const after = await ev(`(() => { const a = window.__appstate, t = ${layerOf(TREE)}, g = ${layerOf(TERRAIN)};
      return { trees: t.objects.length, ground: t.ground, terrainHash: g.hash, report: t.report.value, terrain: g.report.value, cells: g.objects.length }; })()`);
  check('trees moved onto the terrain', after.ground[0] === after.terrainHash && after.report?.onTerrain > 0 && after.trees === before.objects, after.report);
  check('terrain meets the plinths', after.terrain?.median !== null && after.terrain?.median < 0.5 && after.terrain?.checkedBuildings > 50, after.terrain);

  const seated = await ev(`(() => {
      const a = window.__appstate, t = ${layerOf(TREE)}, g = ${layerOf(TERRAIN)};
      const world = (o, i) => { const m = o.writeModel(new Float32Array(16)), p = o.meshData.positions;
        const x = p[3*i], y = p[3*i+1], z = p[3*i+2];
        return [m[0]*x + m[4]*y + m[8]*z + m[12], m[1]*x + m[5]*y + m[9]*z + m[13], m[2]*x + m[6]*y + m[10]*z + m[14]]; };
      const to = t.obstacle, go = g.obstacle, gi = go.meshData.indices;
      const tris = [];
      for (let k = 0; k < gi.length; k += 3) tris.push([world(go, gi[k]), world(go, gi[k+1]), world(go, gi[k+2])]);
      const height = (x, z) => { for (const [A, B, C] of tris) {
          const d = (B[2] - C[2]) * (A[0] - C[0]) + (C[0] - B[0]) * (A[2] - C[2]);
          if (Math.abs(d) < 1e-12) continue;
          const l1 = ((B[2] - C[2]) * (x - C[0]) + (C[0] - B[0]) * (z - C[2])) / d, l2 = ((C[2] - A[2]) * (x - C[0]) + (A[0] - C[0]) * (z - C[2])) / d, l3 = 1 - l1 - l2;
          if (l1 >= -1e-6 && l2 >= -1e-6 && l3 >= -1e-6) return l1 * A[1] + l2 * B[1] + l3 * C[1]; } return undefined; };
      let onTerrain = 0, worst = 0;
      for (const g2 of to.groups) {
        let cx = 0, cz = 0, base = Infinity;
        for (let v = g2.vertexFirst; v < g2.vertexFirst + 12; ++v) { const w = world(to, v); cx += w[0] / 12; cz += w[2] / 12; base = Math.min(base, w[1]); }
        const h = height(cx, cz);
        if (h === undefined) continue;
        ++onTerrain; worst = Math.max(worst, Math.abs(base - h));
      }
      return { onTerrain, worst: +worst.toFixed(4) }; })()`);
  check('tree bases sit on the terrain surface', seated.onTerrain > 0 && seated.worst < 0.01, seated);

  const fmzk = await upload('fmzk.zip', 'roads');
  if (fmzk.ok) {
    await sleep(1000);
    const layers = await ev(`(() => { const a = window.__appstate; return a.layers.value.filter(l => l.category === ${ROAD} || l.category === ${SURFACE})
        .map(l => ({ c: l.category, n: l.objects.length, ids: l.objects.map(o => o.info.id), g: (l.ground || []).length, r: l.report.value, colours: l.obstacle.vertexAlbedo, overlays: l.obstacle.groupHighlights.length })); })()`);
    check('one FMZK drop gives roads and surfaces', layers.length === 2 && layers.some(l => l.c === ROAD && l.ids.includes('Fahrbahn')) && layers.some(l => l.c === SURFACE && l.ids.includes('Grünfläche')),
      layers.map(l => ({ c: l.c, n: l.n, triangles: l.r?.triangles, onTerrain: l.r?.onTerrain, onPlinths: l.r?.onBuildings })));
    check('road classes are coloured per vertex, without overlays', layers.every(l => l.colours === true && l.overlays === 0), layers.map(l => [l.colours, l.overlays]));
    const fmzkRequest = await ev(`window.__appstate.requestBody().Environment.filter(e => e.Kind === 'roads' || e.Kind === 'surfaces').map(e => e.Simulate)`);
    check('roads and surfaces are not simulated by default', fmzkRequest.length === 2 && fmzkRequest.every(s => s === false), fmzkRequest);
    await ev(`window.__appstate.frameLayer(${layerOf(ROAD)})`);
    await sleep(800);
    const roadsShot = await shot('roads');
    await ev(`window.__appstate.setCategoryVisible(${ROAD}, false)`);
    await sleep(500);
    const roadPixels = diff(roadsShot, await shot());
    check('road category off removes the roads', roadPixels > 100, { pixels: roadPixels });
    await ev(`window.__appstate.setCategoryVisible(${ROAD}, true)`);
    await sleep(500);
    check('road category on again is identical', diff(roadsShot, await shot()) === 0);
    const spot = await ev(`(() => { const o = ${layerOf(ROAD)}.obstacle, m = o.writeModel(new Float32Array(16)), p = o.meshData.positions, g = o.groups[0];
        const v = g.vertexFirst + Math.floor(g.vertexCount / 2), x = p[3*v], y = p[3*v+1], z = p[3*v+2];
        return { x: m[0]*x + m[4]*y + m[8]*z + m[12], y: m[1]*x + m[5]*y + m[9]*z + m[13], z: m[2]*x + m[6]*y + m[10]*z + m[14] }; })()`);
    await pose({ x: spot.x + 35, y: spot.y + 30, z: spot.z + 35 }, spot);
    await sleep(800);
    await shot('roadsclose');
  }

  const facade = await ev(`(async () => {
      const res = await fetch('/facade.obj');
      if (!res.ok) return { ok: false };
      await window.__appstate.uploadFieldModel(new File([await res.blob()], 'facade.obj', { type: 'text/plain' }));
      return { ok: true }; })()`, true);
  if (facade.ok) {
    for (let i = 0; i < 300; ++i) { await sleep(2000); if (await ev(`window.__appstate.obstacles.value.some(o => o.category === 2 && o.meshData)`)) break; }
    await ev(`(async () => { const a = window.__appstate; await a.loadSiteReference(new File([await (await fetch('/site.json')).blob()], 'site.json')); await a.alignFacade(); })()`, true);
    const aligned = await ev(`window.__appstate.facadeAlignment.value && JSON.parse(JSON.stringify(window.__appstate.facadeAlignment.value))`);
    check('facade still aligns with trees and terrain loaded', aligned?.buildingId === '094975' && Math.abs(aligned.geoReference.rotation - 60.13) < 0.05, aligned?.geoReference);
  }

  const request = await ev(`(() => { const r = window.__appstate.requestBody(); return r.Environment.map(e => ({ k: e.Kind, s: e.Simulate, x: !!e.Extent, g: (e.Ground || []).length })); })()`);
  check('defaults reach the request: terrain not simulated', request.find(e => e.k === 'terrain')?.s === false && request.find(e => e.k === 'trees')?.s === true
    && request.filter(e => e.k === 'buildings').every(e => e.s), request);
  await ev(`window.__appstate.categorySwitches[${TREE}].simulate.value = false`);
  const switched = await ev(`window.__appstate.requestBody().Environment.find(e => e.Kind === 'trees').Simulate`);
  check('tree sim switch reaches the request', switched === false);
  await ev(`window.__appstate.categorySwitches[${TREE}].simulate.value = true`);

  await pose({ x: 140, y: 120, z: 160 }, { x: 18, y: 0, z: 0 });
  await sleep(800);
  const above = await shot('above');
  await ev(`window.__appstate.setCategoryVisible(${TREE}, false)`);
  await sleep(500);
  const noTrees = await shot();
  const treePixels = diff(above, noTrees);
  check('tree category off removes the trees', treePixels > 100, { pixels: treePixels });
  await ev(`window.__appstate.setCategoryVisible(${TREE}, true)`);
  await sleep(500);
  check('tree category on again is identical', diff(above, await shot()) === 0);
  await ev(`window.__appstate.setCategoryVisible(${TERRAIN}, false)`);
  await sleep(500);
  const terrainPixels = diff(above, await shot());
  check('terrain category off removes the terrain', terrainPixels > 100, { pixels: terrainPixels });
  await ev(`window.__appstate.setCategoryVisible(${TERRAIN}, true)`);
  await sleep(500);

  const picked = await ev(`(() => { const a = window.__appstate, t = ${layerOf(TREE)};
      let k = 0; t.objects.forEach((o, i) => { if (o.info.height > t.objects[k].info.height) k = i; });
      a.frameObject(t, t.objects[k]); return k; })()`);
  await sleep(800);
  await ev(`(() => { const r = document.querySelector('canvas').getBoundingClientRect(); window.__renderer.pick(r.left + r.width / 2, r.top + r.height / 2, 0); })()`);
  await sleep(kind === 'three' ? 100 : 800);
  const hovered = await ev(`${layerOf(TREE)}.hovered.value`);
  check('picking hits the framed tree', hovered === picked, { picked, hovered });
  await shot('tree');

  await pose({ x: 18.4, y: 8, z: 14 }, { x: 18.4, y: 7, z: 0 });
  await sleep(500);
  await shot('street');
  await pose({ x: 62, y: 9, z: 12 }, { x: 15, y: 7, z: 0 });
  await sleep(500);
  await shot('along');

  if (RUN) {
    await ev(`(() => { const a = window.__appstate; a.totalHours.value = 24; a.renderMode.value = 3; a.run(); })()`);
    let runId = '';
    for (let i = 0; i < 600; ++i) {
      await sleep(1000);
      const s = await ev(`(() => { const a = window.__appstate; return { computing: a.computing.value, runId: a.runId.value, frames: a.history.length }; })()`);
      if (s.runId) runId = s.runId;
      if (runId && !s.computing && s.frames > 0) break;
    }
    const stored = runId ? await ev(`fetch(location.protocol + '//${BACKEND}/simulation/run/${runId}').then(r => r.json())`, true) : null;
    check('run stored with its layers', !!stored && stored.hasEnvironment && stored.environmentLayers >= 4,
      stored && { status: stored.status, buildings: stored.buildings, obstacles: stored.obstacles, layers: stored.environmentLayers });
    if (runId) {
      await ev(`(() => { const a = window.__appstate; for (const l of [...a.layers.value]) a.removeLayer(l); })()`);
      await sleep(500);
      await ev(`window.__appstate.loadStoredRun('${runId}')`, true);
      await sleep(3000);
      const reopened = await ev(`(() => { const a = window.__appstate; return a.layers.value.map(l => ({ c: l.category, missing: l.isMissing, n: l.objects.length, g: (l.ground || []).length })); })()`);
      check('reopened run brings every layer back', reopened.length >= 4 && reopened.every(l => !l.missing)
        && reopened.some(l => l.c === TREE && l.n === after.trees && l.g > 0) && reopened.some(l => l.c === TERRAIN), reopened);
    }
  }

  const errors = logs.filter(l => (l.level === 'exception' || l.level === 'error') && !/flat colour/.test(l.text));
  check('no page errors', errors.length === 0, errors.slice(0, 5));
} catch (err) {
  console.log('FAIL harness', err.message);
  failures.push('harness');
} finally {
  await shutdown(browser);
}
console.log(failures.length ? `FAILED: ${failures.join('; ')}` : 'PASSED');
process.exit(failures.length ? 1 : 0);
