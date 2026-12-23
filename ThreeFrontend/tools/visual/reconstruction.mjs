//Meshes without map coordinates, the facade's unit, size and cut-out, and the scene after a reload.
//
//  node reconstruction.mjs "http://localhost:8080/?debughook=1"
//
//Serve `tile79.gml` and `tile80.gml` beside the build. `mesh.glb` + `frame.json` (a large reconstruction)
//and `facade.obj` + `site.json` + `fav11_seeds_P001.json` are used when they are there. PARTS picks
//some of mesh, scan, facade, reload, run.
import { launch, newPage, collectDiagnostics, sleep, shutdown } from './cdp.mjs';

const [url] = process.argv.slice(2);
const BACKEND = process.env.BACKEND || 'localhost:7215';
const PARTS = (process.env.PARTS || 'mesh,scan,facade,reload,run').split(',');
const W = +(process.env.W || 640), H = +(process.env.H || 400);
const BUILDING = 1, FACADE = 2, RECONSTRUCTION = 7;

const browser = await launch(+(process.env.CDP_PORT || 25417));
let page;
const failures = [];
const check = (name, ok, detail) => {
  console.log(`${ok ? 'ok  ' : 'FAIL'} ${name}${detail !== undefined ? ' ' + JSON.stringify(detail) : ''}`);
  if (!ok) failures.push(name);
};

const ev = async (e, awaitPromise = true) => {
  const r = await page.send('Runtime.evaluate', { expression: e, returnByValue: true, awaitPromise, timeout: 900000 });
  if (r.exceptionDetails) throw new Error(r.exceptionDetails.exception?.description || r.exceptionDetails.text);
  return r.result.value;
};
//Runs the body of an async function in the page, with the app state as `a`.
const run = body => ev(`(async () => { const a = window.__appstate; ${body} })()`);

const mounted = async () => {
  for (let i = 0; i < 60; ++i) { if (await ev(`!!window.__renderer && !!window.__appstate`)) break; await sleep(500); }
  await sleep(1000);
};
const served = file => run(`const r = await fetch('/${file}', { method: 'HEAD' }); return r.ok && !/html/.test(r.headers.get('content-type') || '');`);
const get = file => `new File([await (await fetch('/${file}')).blob()], '${file}')`;
const shot = () => run(`const px = await window.__renderer.renderToPixels(${W}, ${H}, 1, 1, window.__renderer.getCameraPose());
    const v = new Uint8Array(px.data.buffer || px.data); let h = 0; for (let i = 0; i < v.length; ++i) h = (Math.imul(h, 31) + v[i]) | 0; return h;`);
const describe = () => run(`return JSON.parse(JSON.stringify(a.layers.value.map(l => ({ category: l.category, name: l.name, missing: l.isMissing, unplaced: l.isUnplaced, undrawn: l.isUndrawn,
    objects: l.objects.length, simulate: l.simulate.value, excluded: l.excludedIds(), facade: l.facadeIds(), placement: l.placement, cutout: l.cutout, state: l.alignment?.state,
    at: l.obstacle && [l.obstacle.px.value, l.obstacle.py.value, l.obstacle.pz.value, l.obstacle.rotationY.value] }))));`);

//The buildings on screen as a binary STL in another unit, turned and moved: a mesh whose place is known.
const copyOf = (mirror) => `(() => {
    const triangles = [];
    for (const l of a.layers.value.filter(l => l.category === ${BUILDING})) {
      const m = l.obstacle.writeModel(new Float32Array(16)), p = l.obstacle.meshData.positions, f = l.obstacle.faces;
      for (let i = 0; i < f.length; ++i) { const v = 3 * f[i], x = p[v], y = p[v + 1], z = p[v + 2];
        triangles.push(m[0]*x + m[4]*y + m[8]*z + m[12], m[1]*x + m[5]*y + m[9]*z + m[13], m[2]*x + m[6]*y + m[10]*z + m[14]); }
    }
    const n = triangles.length / 9, view = new DataView(new ArrayBuffer(84 + 50 * n)); view.setUint32(80, n, true);
    const c = Math.cos(0.65), s = Math.sin(0.65);
    for (let t = 0; t < n; ++t) for (let k = 0; k < 3; ++k) {
      const i = 9 * t + 3 * (${mirror} ? 2 - k : k), x = (${mirror} ? -1 : 1) * triangles[i], y = triangles[i + 1], z = triangles[i + 2], o = 84 + 50 * t + 12 + 12 * k;
      view.setFloat32(o, 100 * (c * x + s * z) + 5000, true); view.setFloat32(o + 4, 100 * y - 300, true); view.setFloat32(o + 8, 100 * (c * z - s * x) - 7000, true);
    }
    return new File([view.buffer], '${mirror ? 'mirrored' : 'copy'}.stl');
  })()`;
const meshOf = name => `a.layers.value.find(l => l.category === ${RECONSTRUCTION} && l.name === '${name}')`;

try {
  page = await newPage(browser.port); await page.ready;
  const logs = collectDiagnostics(page);
  await page.send('Runtime.enable'); await page.send('Log.enable'); await page.send('Page.enable');
  await page.send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 800, deviceScaleFactor: 1, mobile: false });
  await page.send('Page.navigate', { url });
  await mounted();
  console.log(`backend: ${await ev(`window.__renderer.kind`)}`);

  if (PARTS.includes('mesh')) {
    const early = await run(`await a.uploadReconstructions([new File(['x'], 'early.stl')]); return { n: a.layers.value.length, status: a.environmentStatus.value };`);
    check('a mesh needs the buildings first', early.n === 0 && /buildings/.test(early.status), early.status);
  }
  for (const tile of ['tile79.gml', 'tile80.gml']) await run(`await a.uploadEnvironment(${get(tile)});`);
  check('buildings loaded', (await describe()).map(l => l.objects).join() === '192,80');

  if (PARTS.includes('mesh')) {
    const found = await run(`await a.uploadReconstructions([${copyOf(false)}]);
        const l = ${meshOf('copy.stl')}, b = a.layers.value.filter(l => l.category === ${BUILDING}).map(l => l.envelope);
        const all = [0, 1, 2].map(i => Math.min(...b.map(e => e[i]))).concat([3, 4, 5].map(i => Math.max(...b.map(e => e[i]))));
        return { status: a.environmentStatus.value, state: l?.alignment?.state, unit: l?.placement?.scale, drawn: !!l?.obstacle, edge: l?.alignment?.edgeError,
          off: l && Math.max(...l.envelope.map((v, i) => Math.abs(v - all[i]))) };`);
    check('a mesh in centimetres is found by its shape', found.state === 'fitted' && Math.abs(found.unit / 0.01 - 1) < 1e-3, found);
    check('it lies on the buildings it was copied from', found.off < 0.05, found.off);
    const request = await run(`return a.requestBody().Environment.map(e => ({ k: e.Kind, s: e.Simulate, p: !!e.Placement }));`);
    check('it is drawn but not simulated by default', found.drawn && request[2]?.k === 'reconstructions' && request[2].p && !request[2].s, request);

    const rejected = await run(`await a.uploadReconstructions([${copyOf(true)}]); const l = ${meshOf('mirrored.stl')};
        return { state: l?.alignment?.state, message: l?.alignment?.message, drawn: !!l?.obstacle, asked: a.requestBody().Environment.length };`);
    check('a mirrored mesh is refused, with a reason', rejected.state === 'rejected' && rejected.message.length > 20 && !rejected.drawn && rejected.asked === 3, rejected);
    await run(`a.activeTab.value = 'tab-environment'; for (const d of document.querySelectorAll('.envSection')) d.open = true;`);
    await sleep(500);
    const card = await ev(`[...document.querySelectorAll('[data-placement]')].map(e => e.textContent)`);
    console.log(JSON.stringify(card));
    await run(`a.removeLayer(${meshOf('mirrored.stl')});`);
  }

  if (PARTS.includes('scan') && await served('mesh.glb')) {
    const scan = await run(`await a.uploadReconstructions([${get('mesh.glb')}, ${get('frame.json')}]); const l = ${meshOf('mesh.glb')};
        return { state: l?.alignment?.state, message: l?.alignment?.message, undrawn: l?.isUndrawn, sim: a.requestBody().Environment.find(e => e.Name === 'mesh.glb')?.Simulate };`);
    check('the city scan keeps its frame file and is not drawn', scan.state === 'declared' && scan.undrawn && scan.sim === false, scan);
  }

  const facade = PARTS.includes('facade') && await served('facade.obj');
  if (facade) {
    await run(`await a.uploadFieldModel(${get('facade.obj')});`);
    const model = await run(`return { hash: a.fieldModelHash.value, frame: a.fieldModelFrame.value, message: a.fieldModelMessage.value, trays: a.terrainList.length };`);
    check('facade read in metres', model.hash.length === 64 && model.frame.unit === 1 && model.frame.up === 'Z' && model.trays > 500, model);
    await run(`await a.loadSiteReference(${get('site.json')}); await a.uploadSeedsDistribution(${get('fav11_seeds_P001.json')});`);
    const places = `a.seeds.value.map(s => { const t = a.terrainList[s.fieldIndex.value], p = s.worldPosition();
        return [(p.x - t.posx()) / t.sx(), (t.posy() + t.sy() - p.y), (p.z - t.posz()) / t.sz()]; })`;
    const width = `(() => { const p = a.obstacles.value.find(o => o.category === ${FACADE} && o.meshData).meshData.positions; let l = 1e9, h = -1e9;
        for (let i = 0; i < p.length; i += 3) { l = Math.min(l, p[i]); h = Math.max(h, p[i]); } return h - l; })()`;
    const own = await run(`window.__before = ${places}; return { seeds: a.seeds.value.length, width: ${width}, depth: Math.max(...window.__before.map(p => Math.abs(p[1] - 0.01))) };`);
    await run(`await a.alignFacade();`);
    const aligned = await run(`const r = a.facadeAlignment.value; return { status: a.facadeAlignStatus.value, id: r?.buildingId, rotation: r?.geoReference.rotation, factor: r?.sizeFactor, target: r?.targetWidth, offset: r?.offsetAt300 };`);
    check('facade aligned, with its size compared', aligned.id === '094975' && Math.abs(aligned.rotation - 60.13) < 0.05 && Math.abs(aligned.factor - 1.0208) < 0.002, aligned);
    const layers = await describe();
    const home = layers.find(l => l.facade.length > 0);
    check('the facade building is cut and still simulated', !!home?.cutout && home.excluded.length === 0 && home.facade.join() === '094975', home && { cutout: home.cutout, excluded: home.excluded });
    check('every reconstruction is cut too', layers.filter(l => l.category === RECONSTRUCTION && !l.unplaced).every(l => l.cutout && !l.cutout.objects));

    await run(`await a.fitFacade(true);`);
    const fitted = await run(`const b = window.__before; return { fit: a.fieldModelFrame.value.fit, factor: a.facadeAlignment.value.sizeFactor, width: ${width}, target: a.facadeAlignment.value.targetWidth,
        seeds: Math.max(...${places}.map((p, i) => Math.max(...p.map((v, k) => Math.abs(v - b[i][k]))))) };`);
    check('fitted to the wall', Math.abs(fitted.width - own.width * fitted.fit) < 0.01 && Math.abs(fitted.factor - 1) < 0.002, { own: own.width, ...fitted });
    check('every seed keeps its place in its tray', own.seeds > 100 && fitted.seeds < 1e-3, { seeds: own.seeds, moved: fitted.seeds, depth: own.depth });
    await run(`await a.fitFacade(false);`);
    const back = await run(`const b = window.__before; return { width: ${width}, fit: a.fieldModelFrame.value.fit, seeds: Math.max(...${places}.map((p, i) => Math.max(...p.map((v, k) => Math.abs(v - b[i][k]))))) };`);
    check('and back', back.fit === 1 && Math.abs(back.width - own.width) < 1e-6 && back.seeds < 1e-4, back);
  }

  if (PARTS.includes('reload')) {
    const pose = `{ const r = window.__renderer, p = r.getCameraPose(); r.setCameraPose({ ...p, position: { x: 140, y: 120, z: 160 }, target: { x: 18, y: 0, z: 0 }, far: 3000 }); }`;
    await run(`a.showSeeds.value = false; ${pose}`);
    await sleep(500);
    const before = { layers: await describe(), picture: await shot(), site: await run(`return [a.latitude.value, a.azimuth.value, a.fieldModelHash.value, a.fieldModelFrame.value.fit];`) };
    await page.send('Page.reload'); await sleep(1500); await mounted();
    for (let i = 0; i < 120; ++i) {
      if (await run(`return a.layers.value.length === ${before.layers.length} && (${!facade} || a.obstacles.value.some(o => o.category === ${FACADE}));`)) break;
      await sleep(500);
    }
    await run(`a.showSeeds.value = false; ${pose}`);
    await sleep(1000);
    const after = { layers: await describe(), picture: await shot(), site: await run(`return [a.latitude.value, a.azimuth.value, a.fieldModelHash.value, a.fieldModelFrame.value.fit];`) };
    check('a reload brings every layer back with its settings', JSON.stringify(before.layers) === JSON.stringify(after.layers), after.layers.map(l => [l.name, l.missing, l.state]));
    check('and the site and the facade', JSON.stringify(before.site) === JSON.stringify(after.site), after.site);
    check('the picture is the same', before.picture === after.picture);
    const files = await run(`await a.refreshDatasets(); return a.datasets.value.map(d => [d.kind, d.name]);`);
    check('the files are listed', files.some(f => f[0] === 'buildings'), files);
  }

  if (PARTS.includes('run')) {
    const simulate = async (start, previous = '') => {
      await run(`a.randomize.value = false; a.totalHours.value = 48; a.hoursPerTick.value = 4; a.renderMode.value = 3; void ${start};`);
      let id = '';
      for (let i = 0; i < 300; ++i) {
        await sleep(1000);
        const s = await run(`return { computing: a.computing.value, id: a.runId.value, renderer: a.renderer.value, message: a.fieldModelMessage.value };`);
        if (s.id && s.id !== previous) id = s.id;
        if (s.renderer === 'error') throw new Error(`the run failed: ${s.message}`);
        if (id && !s.computing) break;
      }
      return id;
    };
    const frames = id => run(`const n = (await (await fetch('//${BACKEND}/simulation/run/${id}')).json()).lastStep; let h = 0, size = 0;
        for (let i = 0; i < n; ++i) { const b = new Uint8Array(await (await fetch('//${BACKEND}/simulation/run/${id}/frame/' + i)).arrayBuffer()); size += b.length; for (const v of b) h = (Math.imul(h, 31) + v) | 0; } return { n, size, h };`);
    const first = await simulate('a.run()');
    const stored = await run(`return (await (await fetch('//${BACKEND}/simulation/run/${first}/request')).json()).Environment.map(e => [e.Kind, !!e.Placement, !!e.Cutout, e.Simulate]);`);
    const now = await describe();
    check('the stored request carries placements and cut-outs', stored.length === now.filter(l => !l.unplaced).length
      && stored.filter(e => e[1]).length === now.filter(l => l.placement).length && stored.filter(e => e[2]).length === now.filter(l => l.cutout).length, stored);
    const meta = await run(`return await (await fetch('//${BACKEND}/simulation/run/${first}')).json();`);
    await run(`for (const l of [...a.layers.value]) a.removeLayer(l);`);
    const second = await simulate(`(async () => { await a.forkStoredRun(${JSON.stringify(meta)}); await a.run(); })()`, first);
    const again = await describe();
    const slim = l => JSON.stringify([l.category, l.placement, l.cutout, l.excluded, l.facade, l.at]);
    check('a fork brings the same layers back', now.filter(l => !l.unplaced).map(slim).sort().join() === again.map(slim).sort().join());
    const [one, two] = [await frames(first), await frames(second)];
    check('and computes the same frames', first !== second && one.n > 0 && JSON.stringify(one) === JSON.stringify(two), { first, second, one, two });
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
