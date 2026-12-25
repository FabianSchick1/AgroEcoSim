//Point clouds turned into buildings, trees and ground, and the switch between them and the city's data.
//
//  node cityscan.mjs "http://localhost:8080/?debughook=1"
//
//Serve these beside the build: `scan.laz`, a coloured cloud with map coordinates around FAV11, and
//`tile79.gml`. Used when they are there: `local.ply` (the same place without coordinates), `facade.obj` +
//`site.json`, `fmzk.zip`, `trees.json`, `terrain.dxf`. PARTS picks some of scan, source, local, facade,
//reload, run. Deletes the scans it made, by their id.
import { launch, newPage, collectDiagnostics, sleep, shutdown } from './cdp.mjs';
import { writeFileSync } from 'node:fs';

const [url] = process.argv.slice(2);
const BACKEND = process.env.BACKEND || 'localhost:7215';
const PARTS = (process.env.PARTS || 'scan,source,facade,reload,local,run').split(',');
const OUT = process.env.OUT;
const W = +(process.env.W || 640), H = +(process.env.H || 400);
const BUILDING = 1, FACADE = 2, TREE = 3, ROAD = 4, TERRAIN = 6;

const browser = await launch(+(process.env.CDP_PORT || 25419));
let page;
const made = [];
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
const until = async (condition, seconds, what) => {
  for (let i = 0; i < 2 * seconds; ++i) { if (await run(`return !!(${condition});`)) return; await sleep(500); }
  throw new Error(`waited ${seconds} s for ${what}`);
};
const mounted = async () => {
  for (let i = 0; i < 60; ++i) { if (await ev(`!!window.__renderer && !!window.__appstate`)) break; await sleep(500); }
  await sleep(1000);
};
const served = file => run(`const r = await fetch('/${file}', { method: 'HEAD' }); return r.ok && !/html/.test(r.headers.get('content-type') || '');`);
const get = file => `new File([await (await fetch('/${file}')).blob()], '${file}')`;

const shot = async name => {
  const data = Buffer.from(await run(`const px = await window.__renderer.renderToPixels(${W}, ${H}, 1, 1, window.__renderer.getCameraPose());
      let s = '', v = new Uint8Array(px.data.buffer || px.data);
      for (let i = 0; i < v.length; i += 0x8000) s += String.fromCharCode.apply(null, v.subarray(i, i + 0x8000));
      return btoa(s);`), 'base64');
  if (OUT && name) writeFileSync(`${OUT}/${name}.rgba`, data);
  return data;
};
const differing = (a, b) => {
  let n = 0;
  for (let i = 0; i < a.length; i += 4)
    if (Math.max(Math.abs(a[i] - b[i]), Math.abs(a[i + 1] - b[i + 1]), Math.abs(a[i + 2] - b[i + 2])) > 2) ++n;
  return n;
};
const lookDown = async () => {
  await run(`const l = a.layers.value.find(l => l.isScan && l.category === ${BUILDING}); a.frameLayer(l);`);
  await sleep(800);
};
const layers = () => run(`return JSON.parse(JSON.stringify(a.layers.value.map(l => ({ category: l.category, hash: l.hash, scan: l.isScan, name: l.name, missing: l.isMissing,
    drawn: !!l.obstacle?.visible.value, objects: l.objects.length, ground: l.ground, extent: l.extent, cutout: l.cutout, simulate: l.simulate.value }))));`);
const request = () => run(`return a.requestBody().Environment.map(e => [e.Kind, e.Hash.slice(0, 6), e.Simulate]);`);
const latest = `a.scans.list.value[0]`;
//The section, as the user works it.
const openTab = () => run(`a.activeTab.value = 'tab-environment'; await new Promise(r => setTimeout(r, 300)); for (const d of document.querySelectorAll('.envSection')) d.open = true; await new Promise(r => setTimeout(r, 300));`);
const click = text => run(`const b = [...document.querySelectorAll('[data-scan] button')].find(b => b.textContent === '${text}' && !b.disabled); if (!b) return false; b.click(); return true;`);
const drop = async files => {
  await run(`const t = new DataTransfer(); ${files.map(f => `t.items.add(${get(f)});`).join(' ')}
      const area = [...document.querySelectorAll('.dropdown-area')].find(d => /POINT CLOUD/.test(d.textContent));
      area.dispatchEvent(new DragEvent('drop', { dataTransfer: t, bubbles: true }));`);
  await sleep(300);
  await until(`!a.scans.upload.value && a.scans.list.value.length > ${made.length}`, 300, 'the upload');
  made.push(await run(`return ${latest}.id;`));
};
const working = `['waiting', 'running'].includes(${latest}.state)`;

try {
  page = await newPage(browser.port); await page.ready;
  const logs = collectDiagnostics(page);
  await page.send('Runtime.enable'); await page.send('Log.enable'); await page.send('Page.enable');
  await page.send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 800, deviceScaleFactor: 1, mobile: false });
  await page.send('Page.navigate', { url });
  await mounted();
  console.log(`backend: ${await ev(`window.__renderer.kind`)}`);
  await run(`await a.scans.refresh();`);
  const others = await run(`return a.scans.list.value.length;`);
  if (others > 0) throw new Error(`the server already has ${others} scans; use one with an empty store`);

  if (PARTS.includes('scan')) {
    await openTab();
    await drop(['scan.laz']);
    check('a dropped cloud becomes a scan that waits to be started', await run(`return ${latest}.state === 'open' && ${latest}.name === 'scan';`));
    check('it is started from its card', await click('Reconstruct'));
    await until(`${latest}.state === 'running'`, 20, 'the start');
    const stages = new Set();
    for (let i = 0; i < 600 && await run(`return ${working};`); ++i) { stages.add(await run(`return document.querySelector('[data-scan] progress')?.parentElement.textContent;`)); await sleep(300); }
    check('the card tells what is being done', stages.size > 3, [...stages]);
    await until(`!a.environmentBusy.value && a.layers.value.filter(l => l.isScan).length === 3`, 60, 'the layers');
    const now = await layers();
    check('buildings, ground and trees appear without any other data', now.map(l => l.category).sort().join() === `${BUILDING},${TREE},${TERRAIN}` && now.every(l => l.drawn), now.map(l => [l.category, l.objects]));
    check('they fix the place of the scene', await run(`return !!a.geoReference.value && Math.abs(a.latitude.value - 48.2) < 0.1;`));
    check('buildings and trees are simulated, the ground is not', (await request()).map(e => [e[0], e[2]]).sort().join() === 'buildings,true,terrain,false,trees,true', await request());
    const card = await run(`return document.querySelector('[data-scan]').textContent;`);
    check('the card reports what was found', /buildings · .* trees · .* triangles/.test(card) && /guessed/.test(card) && /Placed by its coordinates/.test(card), card);

    await lookDown();
    const plain = await shot('scan');
    const again = await shot();
    check('the picture is stable', differing(plain, again) === 0);
    const box = `document.querySelector('[name=scan-guessed]')`;
    await run(`${box}.click();`); await sleep(800);
    const marked = await shot('guessed');
    check('guessed parts can be marked', differing(plain, marked) > 200, { pixels: differing(plain, marked) });
    await run(`${box}.click();`); await sleep(800);
    check('and look as before afterwards', differing(plain, await shot()) === 0);
  }

  if (PARTS.includes('source')) {
    await run(`await a.uploadEnvironment(${get('tile79.gml')}, 'buildings');`);
    await sleep(800);
    check('the city model is used once it is loaded, the scan stays', (await layers()).filter(l => l.category === BUILDING).map(l => `${l.scan}:${l.drawn}`).sort().join() === 'false:true,true:false');
    await openTab();
    const radio = origin => run(`const r = document.querySelector('[name=source-${BUILDING}][value=${origin}]'); r.click(); await new Promise(r => setTimeout(r, 300));`);
    const used = () => run(`return document.querySelector('[data-source]')?.dataset.source;`);
    check('the section has the switch', await used() === 'city', await used());
    await lookDown();
    const city = await shot('city');
    await radio('scan'); await until(`!a.environmentBusy.value`, 30, 'the switch'); await sleep(800);
    const scan = await shot('scanagain');
    check('switching shows the scan instead', await used() === 'scan' && differing(city, scan) > 1000, { pixels: differing(city, scan) });
    check('and simulates only the scan', (await request()).filter(e => e[0] === 'buildings').map(e => e[2]).sort().join() === 'false,true', await request());
    await run(`document.querySelector('[name=both-${BUILDING}]').click();`); await sleep(800);
    check('both can be shown', (await layers()).filter(l => l.category === BUILDING).every(l => l.drawn));
    await run(`document.querySelector('[name=both-${BUILDING}]').click();`); await sleep(800);
    check('and one again', differing(scan, await shot()) === 0);

    if (await served('fmzk.zip')) {
      const hash = (await layers()).find(l => l.scan).hash;
      await run(`await a.uploadEnvironment(${get('fmzk.zip')}, 'roads');`); await sleep(500);
      const roads = (await layers()).find(l => l.category === ROAD);
      check('roads lie on the scan\'s ground', roads?.ground?.join() === `${hash}:terrain,${hash}:buildings`, roads?.ground?.map(g => g.slice(0, 6) + g.slice(64)));
      const report = await run(`return a.layers.value.find(l => l.category === ${ROAD}).report.value;`);
      check('and the server found that ground', report?.onTerrain > 0, report && { onTerrain: report.onTerrain, onBuildings: report.onBuildings, onNothing: report.onNothing });
    }
  }

  const facade = PARTS.includes('facade') && await served('facade.obj');
  if (facade) {
    await run(`await a.uploadFieldModel(${get('facade.obj')}); await a.loadSiteReference(${get('site.json')}); await a.alignFacade();`);
    const aligned = () => run(`const r = a.facadeAlignment.value; return { status: a.facadeAlignStatus.value, id: r?.buildingId, scan: a.layers.value.find(l => l.hash === r?.layerHash)?.isScan, rotation: r?.geoReference.rotation, factor: r?.sizeFactor };`);
    const onScan = await aligned();
    check('the facade aligns with the scan\'s wall', onScan.scan === true && Math.abs(onScan.rotation - 60.13) < 0.1, onScan);
    check('its box is cut out of everything from the scan', (await layers()).filter(l => l.scan).every(l => l.cutout && !l.cutout.objects));
    await lookDown(); await shot('facade');
    if (PARTS.includes('source')) {
      await run(`await a.chooseSource(${BUILDING}, 'city');`);
      const onCity = await aligned();
      check('switching to the city model moves it to that wall', onCity.scan === false && Math.abs(onCity.rotation - 60.13) < 0.05, onCity);
      await run(`a.facadeReference.value = {}; await a.chooseSource(${BUILDING}, 'scan');`);
      const back = await aligned();
      check('and back, without a reference position', back.scan === true && Math.abs(back.rotation - onScan.rotation) < 0.1, back);
    }
  }

  if (PARTS.includes('reload')) {
    await lookDown();
    const pose = await run(`return JSON.stringify(window.__renderer.getCameraPose());`);
    const before = { layers: await layers(), request: await request(), picture: await shot() };
    await sleep(1000);
    await page.send('Page.reload'); await sleep(1500); await mounted();
    await until(`a.layers.value.length === ${before.layers.length} && (${!facade} || a.obstacles.value.some(o => o.category === ${FACADE}))`, 60, 'the scene');
    await sleep(1500);
    await run(`window.__renderer.setCameraPose(${pose});`); await sleep(800);
    const after = { layers: await layers(), request: await request(), picture: await shot() };
    check('a reload brings the scan and the choice back', JSON.stringify(before.layers) === JSON.stringify(after.layers) && JSON.stringify(before.request) === JSON.stringify(after.request), after.request);
    check('with the same picture', differing(before.picture, after.picture) === 0, { pixels: differing(before.picture, after.picture) });
    check('and the scan is still listed', await run(`return a.scans.list.value.length === ${made.length};`));
    await run(`await a.refreshDatasets();`);
    check('the result is among the files', await run(`return a.datasets.value.some(d => d.kind === 'scan');`), await run(`return a.datasets.value.map(d => [d.kind, d.name]);`));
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
    const before = await layers(), asked = await request();
    const first = await simulate('a.run()');
    const meta = await run(`return await (await fetch('//${BACKEND}/simulation/run/${first}')).json();`);
    await run(`a.removeLayers([...a.layers.value]); for (const s of Object.values(a.layerSources)) s.chosen.value = 'city';`);
    const second = await simulate(`(async () => { await a.forkStoredRun(${JSON.stringify(meta)}); await a.run(); })()`, first);
    const slim = l => JSON.stringify([l.category, l.hash, l.scan, l.drawn, l.ground, l.cutout]);
    check('a stored run brings its scan and its choice back', before.map(slim).sort().join() === (await layers()).map(slim).sort().join() && JSON.stringify(asked.sort()) === JSON.stringify((await request()).sort()), await request());
    const [one, two] = [await frames(first), await frames(second)];
    check('and computes the same frames', first !== second && one.n > 0 && JSON.stringify(one) === JSON.stringify(two), { one, two });
  }

  if (PARTS.includes('local') && await served('local.ply')) {
    await run(`a.removeLayers(a.layers.value.filter(l => l.isScan)); if (!a.layers.value.some(l => l.category === ${BUILDING})) await a.uploadEnvironment(${get('tile79.gml')}, 'buildings');`);
    await openTab();
    await drop(['local.ply']);
    await run(`const f = document.querySelector('[data-scan] [name=scan-city]'); if (f.checked) f.click();`); await sleep(300);
    await click('Reconstruct'); await until(`!${working} && ${latest}.state !== 'open'`, 120, 'the refusal');
    const refused = await run(`return { state: ${latest}.state, message: ${latest}.message, shown: document.querySelector('[data-scan] .envWarning')?.textContent };`);
    check('a cloud without coordinates is refused without the city model, with a reason', refused.state === 'failed' && refused.shown === refused.message, refused);
    await run(`document.querySelector('[data-scan] [name=scan-city]').click();`); await sleep(300);
    await click('Reconstruct'); await sleep(1000); await until(`!${working}`, 300, 'the reconstruction');
    const placed = await run(`return { state: ${latest}.state, placed: ${latest}.report?.placed, off: ${latest}.report?.offCityModel, message: ${latest}.message };`);
    check('with the city model it finds its place', placed.state === 'done' && placed.placed === 'fitted' && placed.off < 0.3, placed);

    await click('Reconstruct again'); await until(`${latest}.state === 'running'`, 20, 'the start');
    await click('Cancel'); await until(`!${working}`, 20, 'the cancellation');
    check('a reconstruction can be cancelled, and the last result stays', await run(`return ${latest}.state === 'cancelled' && !!${latest}.result;`));
  }

  //A run that has only just begun has no timeline yet; the page asks again.
  const errors = logs.filter(l => (l.level === 'exception' || l.level === 'error') && !/flat colour/.test(l.text) && !/404 .*\/run\/\w+\/index$/.test(l.text));
  check('no page errors', errors.length === 0, errors.slice(0, 5));
} catch (err) {
  console.log('FAIL harness', err.message);
  failures.push('harness');
} finally {
  try { for (const id of made) await run(`await fetch('//${BACKEND}/simulation/scans/${id}', { method: 'DELETE' });`); }
  catch (err) { console.log('could not delete the scans', err.message); }
  await shutdown(browser);
}
console.log(failures.length ? `FAILED: ${failures.join('; ')}` : 'PASSED');
process.exit(failures.length ? 1 : 0);
