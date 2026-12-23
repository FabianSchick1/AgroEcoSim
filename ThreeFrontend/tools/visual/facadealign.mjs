import { launch, newPage, collectDiagnostics, sleep, shutdown } from './cdp.mjs';
import { writeFileSync } from 'node:fs';

const [url] = process.argv.slice(2);
const W = +(process.env.W || 960), H = +(process.env.H || 600);
const OUT = process.env.OUT;
const TILES = (process.env.TILES || 'tile79.gml,tile80.gml').split(',');

const browser = await launch(+(process.env.CDP_PORT || 25411));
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
  if (OUT) writeFileSync(`${OUT}/${name}.rgba`, data);
  return data;
};

const pose = async (position, target) => await ev(`(() => {
    const r = window.__renderer, p = r.getCameraPose();
    r.setCameraPose({ ...p, position: ${JSON.stringify(position)}, target: ${JSON.stringify(target)}, far: Math.max(p.far, 2000) });
    return 'ok'; })()`);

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
  console.log(`backend: ${await ev(`window.__renderer.kind`)}`);

  for (const tile of TILES) {
    const up = await ev(`(async () => {
        const res = await fetch('/${tile}');
        const blob = await res.blob();
        if (!res.ok || !/CityModel/.test(await blob.slice(0, 400).text())) return { ok: false, status: res.status };
        await window.__appstate.uploadEnvironment(new File([blob], '${tile}'));
        return { ok: true, status: window.__appstate.environmentStatus.value }; })()`, true);
    check(`upload ${tile}`, up.ok, up);
  }

  const facade = await ev(`(async () => {
      const res = await fetch('/facade.obj');
      const blob = await res.blob();
      const head = await blob.slice(0, 200).text();
      if (!res.ok || /<html|<!DOCTYPE/i.test(head)) return { ok: false, status: res.status };
      await window.__appstate.uploadFieldModel(new File([blob], 'facade.obj', { type: 'text/plain' }));
      return { ok: true, bytes: blob.size }; })()`, true);
  check('facade served', facade.ok, facade);
  let mesh = null;
  for (let i = 0; i < 600; ++i) {
    await sleep(2000);
    mesh = await ev(`(() => { const o = window.__appstate.obstacles.value.find(o => o.category === 2 && o.meshData);
        return o ? { vertices: o.meshData.positions.length / 3 } : null; })()`);
    if (mesh) break;
  }
  check('facade imported', !!mesh, mesh);

  const reference = await ev(`(async () => {
      const res = await fetch('/site.json');
      await window.__appstate.loadSiteReference(new File([await res.blob()], 'site.json'));
      return { reference: window.__appstate.facadeReference.value, status: window.__appstate.facadeAlignStatus.value }; })()`, true);
  check('site reference read', Number.isFinite(reference.reference.latitude), reference);

  const before = await ev(`(() => { const a = window.__appstate; return { geo: a.geoReference.value, az: a.azimuth.value }; })()`);
  const aligned = await ev(`(async () => {
      const a = window.__appstate;
      await a.alignFacade();
      const r = a.facadeAlignment.value;
      return { status: a.facadeAlignStatus.value, result: r && JSON.parse(JSON.stringify(r)), geo: a.geoReference.value,
               az: a.azimuth.value, lat: a.latitude.value, lon: a.longitude.value, alt: a.altitude.value }; })()`, true);
  check('alignment answered', !!aligned.result && aligned.status === '', { status: aligned.status, before });
  console.log(JSON.stringify(aligned, null, 1));
  check('aligned to building 094975', aligned.result?.buildingId === '094975');
  check('rotation near 60 deg', Math.abs((aligned.geo?.rotation ?? 0) - 60.13) < 0.5, aligned.geo?.rotation);
  check('sun azimuth follows the rotation', Math.abs(aligned.az - aligned.geo.rotation) < 1e-3, aligned.az);

  const fit = await ev(`(() => {
      const a = window.__appstate;
      const layer = a.layers.value.find(l => l.hash === a.facadeAlignment.value.layerHash);
      const o = layer.obstacle, item = layer.objects.find(x => x.info.id === '094975');
      const m = o.writeModel(new Float32Array(16)), p = o.meshData.positions, g = o.groups[item.index];
      const f = a.obstacles.value.find(o => o.category === 2 && o.meshData).meshData.positions;
      let fminX = 1e9, fmaxX = -1e9;
      for (let i = 0; i < f.length; i += 3) { fminX = Math.min(fminX, f[i]); fmaxX = Math.max(fmaxX, f[i]); }
      let onPlane = 0, inFront = 0, best = 1e9, corner = null;
      for (let v = g.vertexFirst; v < g.vertexFirst + g.vertexCount; ++v) {
        const x = p[3*v], y = p[3*v+1], z = p[3*v+2];
        const wx = m[0]*x + m[4]*y + m[8]*z + m[12], wy = m[1]*x + m[5]*y + m[9]*z + m[13], wz = m[2]*x + m[6]*y + m[10]*z + m[14];
        if (wx > fminX - 0.5 && wx < fmaxX + 0.5 && wy < 15 && Math.abs(wz - 0.17) < 0.4) ++onPlane;
        if (wx > fminX + 0.5 && wx < fmaxX - 0.5 && wy < 15 && wz > 0.6) ++inFront;
        const d = Math.hypot(wx - fmaxX, wy, wz - 0.17);
        if (d < best) { best = d; corner = [+wx.toFixed(3), +wy.toFixed(3), +wz.toFixed(3)]; }
      }
      return { facadeX: [fminX, fmaxX], onPlane, inFront, corner, cornerDistance: +best.toFixed(3),
               facadeMarked: item.facade.value, simulated: item.simulate.value, cutout: layer.cutout }; })()`);
  console.log(JSON.stringify(fit));
  check('building wall lies on the facade plane', fit.onPlane >= 4, fit.onPlane);
  check('no building vertex stands in front of the facade', fit.inFront === 0, fit.inFront);
  check('building corner meets the facade end', fit.cornerDistance < 0.3, fit.corner);
  check('facade building marked, cut open and simulated', fit.facadeMarked && fit.simulated && fit.cutout?.objects?.join() === '094975', fit.cutout);

  const request = await ev(`(() => { const r = window.__appstate.requestBody(); return { geo: r.GeoReference, env: r.Environment.map(e => ({ n: e.Name, x: e.Excluded, f: e.FacadeBuildings })) }; })()`);
  check('request carries the rotation', Math.abs(request.geo.Rotation - aligned.geo.rotation) < 1e-9, request);

  const views = {
    street: [{ x: 18.4, y: 8, z: 13 }, { x: 18.4, y: 7, z: 0 }],
    along: [{ x: 62, y: 9, z: 12 }, { x: 15, y: 7, z: 0 }],
    above: [{ x: 18.4, y: 160, z: 120 }, { x: 18.4, y: 0, z: 0 }],
  };
  for (const [name, [position, target]] of Object.entries(views)) {
    await pose(position, target);
    await sleep(800);
    await shot(name);
  }

  const errors = logs.filter(l => (l.level === 'exception' || l.level === 'error') && !/flat colour/.test(l.text));
  check('no console errors', errors.length === 0, errors.slice(0, 5));
} catch (err) {
  console.log('FAIL harness', err.message);
  failures.push('harness');
} finally {
  await shutdown(browser);
}
console.log(failures.length ? `FAILED: ${failures.join(', ')}` : 'PASSED');
process.exit(failures.length ? 1 : 0);
