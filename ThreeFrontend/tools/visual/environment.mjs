import { launch, newPage, collectDiagnostics, sleep, shutdown } from './cdp.mjs';
import { writeFileSync } from 'node:fs';

const [url] = process.argv.slice(2);
const W = +(process.env.W || 640), H = +(process.env.H || 400);
const BACKEND = process.env.BACKEND || 'localhost:7315';
const RUN = process.env.RUN !== '0';
const OUT = process.env.OUT;
const save = (name, img) => { if (OUT) writeFileSync(`${OUT}/${name}.rgba`, img); };

const browser = await launch(+(process.env.CDP_PORT || 25410));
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

const shot = async () => Buffer.from(await ev(`(async () => {
    const px = await window.__renderer.renderToPixels(${W}, ${H}, 1, 1, window.__renderer.getCameraPose());
    let s = '', v = new Uint8Array(px.data.buffer || px.data);
    for (let i = 0; i < v.length; i += 0x8000) s += String.fromCharCode.apply(null, v.subarray(i, i + 0x8000));
    return btoa(s); })()`, true), 'base64');

const content = img => {
  const bg = [img[0], img[1], img[2]];
  let n = 0;
  for (let i = 0; i < img.length; i += 4)
    if (Math.max(Math.abs(img[i] - bg[0]), Math.abs(img[i + 1] - bg[1]), Math.abs(img[i + 2] - bg[2])) > 6) ++n;
  return n;
};

const diff = (a, b) => {
  let n = 0, minX = W, maxX = -1, minY = H, maxY = -1;
  for (let y = 0; y < H; ++y) for (let x = 0; x < W; ++x) {
    const i = (y * W + x) * 4;
    if (Math.max(Math.abs(a[i] - b[i]), Math.abs(a[i + 1] - b[i + 1]), Math.abs(a[i + 2] - b[i + 2])) <= 2) continue;
    ++n;
    if (x < minX) minX = x; if (x > maxX) maxX = x; if (y < minY) minY = y; if (y > maxY) maxY = y;
  }
  return { pixels: n, box: n ? [minX, minY, maxX, maxY] : null };
};

const LAYER = `window.__appstate.layers.value[0]`;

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

  const before = await ev(`(() => { const a = window.__appstate; return {
      far: window.__renderer.getCameraPose().far, lat: a.latitude.value, az: a.azimuth.value }; })()`);
  const empty = await shot();

  const uploaded = await ev(`(async () => {
      const res = await fetch('/tile.gml');
      if (!res.ok) return { ok: false, status: res.status };
      const blob = await res.blob();
      const head = await blob.slice(0, 300).text();
      if (!/CityModel/.test(head)) return { ok: false, head: head.slice(0, 80) };
      await window.__appstate.uploadEnvironment(new File([blob], '105080.gml'));
      const a = window.__appstate, l = a.layers.value[0];
      return { ok: !!l, status: a.environmentStatus.value, objects: l?.objects.length, triangles: l?.triangleCount(),
               geo: a.geoReference.value, lat: a.latitude.value, lon: a.longitude.value, alt: a.altitude.value,
               az: a.azimuth.value, cameraFar: a.cameraFar.value, far: window.__renderer.getCameraPose().far,
               meshes: a.obstacles.value.filter(o => o.layer).length }; })()`, true);
  check('upload produced a layer', uploaded.ok && uploaded.objects === 80, uploaded);
  check('site follows the georeference', Math.abs(uploaded.lat - 48.2004) < 0.001 && Math.abs(uploaded.lon - 16.3688) < 0.001 && uploaded.az === 0,
    { before, lat: uploaded.lat, lon: uploaded.lon, az: uploaded.az });
  check('camera far grew', uploaded.far === uploaded.cameraFar && uploaded.far > before.far, { from: before.far, to: uploaded.far });

  await ev(`window.__appstate.frameLayer(${LAYER})`);
  await sleep(500);
  const framed = await shot();
  const framedContent = content(framed);
  save('framed', framed);
  check('framed layer fills the view', framedContent > W * H * 0.02, { contentPixels: framedContent, emptyScene: content(empty) });

  await ev(`(() => { const l = ${LAYER}; l.visible.value = false; l.touch(); })()`);
  await sleep(300);
  const off = await shot();
  check('layer off removes the buildings', content(off) < framedContent * 0.1, { contentPixels: content(off) });
  await ev(`(() => { const l = ${LAYER}; l.visible.value = true; l.touch(); })()`);
  await sleep(300);
  check('layer on again is identical', diff(framed, await shot()).pixels === 0);

  const tallest = await ev(`(() => { const l = ${LAYER}; let k = 0;
      l.objects.forEach((o, i) => { if (o.info.height > l.objects[k].info.height) k = i; }); return k; })()`);
  const stats0 = await ev(`window.__rendererStats ? window.__rendererStats() : null`);
  await ev(`(() => { const l = ${LAYER}; l.objects[${tallest}].visible.value = false; l.touch(); })()`);
  await sleep(300);
  const hiddenOne = diff(framed, await shot());
  check('hiding one building changes a bounded region', hiddenOne.pixels > 20 && hiddenOne.pixels < framedContent * 0.5, hiddenOne);
  await ev(`(() => { const l = ${LAYER}; l.objects[${tallest}].visible.value = true; l.touch(); })()`);
  await sleep(300);
  check('showing it again is identical', diff(framed, await shot()).pixels === 0);

  const stats1 = await ev(`window.__rendererStats ? window.__rendererStats() : null`);
  await ev(`${LAYER}.setHovered(${tallest})`);
  await sleep(300);
  const hoverShot = await shot();
  save('hover', hoverShot);
  const hovered = diff(framed, hoverShot);
  const stats2 = await ev(`window.__rendererStats ? window.__rendererStats() : null`);
  check('hover highlight is drawn', hovered.pixels > 20 && hovered.pixels < framedContent * 0.5, hovered);
  if (stats1 && stats2)
    check('hover uploads nothing', stats2.atlasUploads === stats1.atlasUploads, { hideUploads: stats1.atlasUploads - stats0.atlasUploads, hoverUploads: stats2.atlasUploads - stats1.atlasUploads });
  await ev(`${LAYER}.setHovered(-1)`);
  await sleep(300);
  check('hover off is identical', diff(framed, await shot()).pixels === 0);

  await ev(`(() => { const l = ${LAYER}; l.setFacade(l.objects[${tallest}], true); })()`);
  await sleep(300);
  await ev(`window.__appstate.frameObject(${LAYER}, ${LAYER}.objects[${tallest}])`);
  await sleep(300);
  const facadeShot = await shot();
  save('facade', facadeShot);
  check('facade mark is drawn', diff(framed, facadeShot).pixels > 20);
  await ev(`window.__appstate.frameLayer(${LAYER})`);

  let hits = 0, tried = 0;
  for (let y = 0.3; y <= 0.71; y += 0.1) for (let x = 0.3; x <= 0.71; x += 0.1) {
    await ev(`(() => { const r = document.querySelector('canvas').getBoundingClientRect();
        window.__renderer.pick(r.left + r.width * ${x}, r.top + r.height * ${y}, 0); })()`);
    await sleep(kind === 'three' ? 0 : 250);
    ++tried;
    if (await ev(`${LAYER}.hovered.value`) >= 0) ++hits;
  }
  await ev(`window.__renderer.pickCancel?.()`);
  check('picking resolves buildings', hits > 0, { tried, hits });

  const request = await ev(`(() => { const r = window.__appstate.requestBody(); return {
      geo: r.GeoReference, env: r.Environment && r.Environment.map(e => ({ ...e, Hash: e.Hash.slice(0, 12) })),
      obstacles: r.Obstacles.length }; })()`);
  const tallestId = await ev(`${LAYER}.objects[${tallest}].info.id`);
  check('request names the layer by hash', request.env?.length === 1 && request.env[0].Excluded.includes(tallestId)
    && request.env[0].FacadeBuildings.includes(tallestId) && request.obstacles === 0 && request.geo?.OriginE === 2725, request);

  if (RUN) {
    await ev(`(() => { const a = window.__appstate; a.totalHours.value = 48; a.renderMode.value = 3; a.run(); })()`);
    let runId = '';
    for (let i = 0; i < 300; ++i) {
      await sleep(1000);
      const s = await ev(`(() => { const a = window.__appstate; return { computing: a.computing.value, runId: a.runId.value, frames: a.history.length }; })()`);
      if (s.runId) runId = s.runId;
      if (runId && !s.computing && s.frames > 0) break;
    }
    const stored = runId ? await ev(`fetch(location.protocol + '//${BACKEND}/simulation/run/${runId}').then(r => r.json())`, true) : null;
    check('run stored with its buildings', !!stored && stored.buildings === 79 && stored.hasEnvironment && stored.environmentLayers === 1,
      stored && { status: stored.status, buildings: stored.buildings, obstacles: stored.obstacles, hasEnvironment: stored.hasEnvironment });

    if (runId && stored?.hasCheckpoint) {
      await ev(`fetch(location.protocol + '//${BACKEND}/simulation/run/${runId}').then(r => r.json()).then(run => window.__appstate.resumeStoredRun(run, 48))`, true);
      let resumed = null;
      for (let i = 0; i < 300; ++i) {
        await sleep(1000);
        resumed = await ev(`fetch(location.protocol + '//${BACKEND}/simulation/run/${runId}').then(r => r.json())`, true);
        if (resumed.status !== 'running' && resumed.lastStep > stored.lastStep && !(await ev(`window.__appstate.computing.value`))) break;
      }
      check('resumed run carries on with its buildings', resumed.status === 'complete' && resumed.lastStep === stored.lastStep * 2 && resumed.buildings === 79,
        { status: resumed.status, from: stored.lastStep, to: resumed.lastStep });
    }

    if (runId) {
      await ev(`window.__appstate.removeLayer(${LAYER})`);
      const cleared = await ev(`window.__appstate.layers.value.length + window.__appstate.obstacles.value.filter(o => o.layer).length`);
      await ev(`window.__appstate.loadStoredRun('${runId}')`, true);
      await sleep(1500);
      const reopened = await ev(`(() => { const a = window.__appstate, l = a.layers.value[0]; return {
          layers: a.layers.value.length, missing: l?.isMissing, objects: l?.objects.length,
          excluded: l?.excludedIds(), facade: l?.facadeIds(), geo: a.geoReference.value,
          meshes: a.obstacles.value.filter(o => o.layer).length }; })()`);
      check('reopened run brings its layer back', cleared === 0 && reopened.layers === 1 && !reopened.missing && reopened.objects === 80
        && reopened.excluded.includes(tallestId) && reopened.facade.includes(tallestId) && reopened.meshes === 1, reopened);
    }
  }

  const errors = logs.filter(l => (l.level === 'exception' || l.level === 'error') && !/flat colour/.test(l.text));
  check('no page errors', errors.length === 0, errors.slice(0, 5));
} finally {
  await shutdown(browser);
}
console.log(failures.length ? `FAILED: ${failures.join('; ')}` : 'ENVIRONMENT OK');
process.exit(failures.length ? 1 : 0);
