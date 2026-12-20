// City-scale depth and real mouse input regression, for both viewport backends.
// CHROME=/path/to/chrome node environmentdepth.mjs 'http://localhost:8080/?gpu=0&debughook=1'
import { readFileSync } from 'node:fs';
import { launch, newPage, collectDiagnostics, sleep, shutdown } from './cdp.mjs';

const [url] = process.argv.slice(2);
const browser = await launch(+(process.env.CDP_PORT || 25430));
let page;
const failures = [];
const check = (name, ok, detail) => {
  console.log(JSON.stringify({ name, ok, detail }));
  if (!ok) failures.push(name);
};
const ev = async expression => {
  const r = await page.send('Runtime.evaluate', { expression, returnByValue: true, awaitPromise: true });
  if (r.exceptionDetails) throw new Error(r.exceptionDetails.exception?.description || r.exceptionDetails.text);
  return r.result.value;
};
try {
  page = await newPage(browser.port); await page.ready;
  const logs = collectDiagnostics(page);
  await page.send('Runtime.enable'); await page.send('Log.enable');
  await page.send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 800, deviceScaleFactor: 1, mobile: false });
  await page.send('Page.navigate', { url });
  for (let i = 0; i < 100; ++i) {
    if (await ev('!!window.__renderer && !!window.__appstate')) break;
    await sleep(200);
  }
  check('requested backend mounted', await ev('window.__renderer.kind') === (url.includes('gpu=1') ? 'webgpu' : 'three'));
  const fixture = readFileSync(new URL('../../tests/__fixtures__/environment-layer.bin', import.meta.url)).toString('base64');
  await ev(`(() => {
    const a = window.__appstate, sample = a.addLayerFromBlob(Uint8Array.from(atob('${fixture}'), c => c.charCodeAt(0)));
    const Layer = sample.constructor;
    const plane = (category, y, color, fan = false, half = 500) => {
      const positions = new Float32Array([-half,y,-half, half,y,-half, half,y,half, -half,y,half, 0,y,0]);
      const indices = fan ? [0,4,1,1,4,2,2,4,3,3,4,0] : [0,2,1,0,3,2];
      const layer = new Layer({ version:1, hash:String(category).repeat(64), category, name:'depth-'+category, crs:'',
        anchorE:0, anchorN:0, anchorH:0, envelope:[-half,-half,0,half,half,50], latitude:NaN, longitude:NaN,
        positions, indices, objects:[{ id:'test', name:'test', vertexFirst:0, vertexCount:5, indexFirst:0,
          indexCounts:[0,indices.length,0,0], height:y, groundHeight:0, roofType:'', parts:1 }] });
      const o = layer.obstacle; o.vertexAlbedo = true;
      for (let v=0; v<o.meshData.colors.length; v+=3) o.meshData.colors.set(color,v);
      return layer;
    };
    window.__depthLayers = [plane(6,0,[1,0,0],true), plane(5,0.1,[0,0,1],true), plane(4,0.1,[0,1,0]), plane(1,2.1,[1,0,1],false,25)];
    a.layers.value = window.__depthLayers;
    a.obstacles.value = a.layers.value.map(l => l.obstacle);
    a.showTerrain.value = false; a.showSeeds.value = false;
    window.__depthInputs = obstacles => ({ obstacles, visible:true, mapping:{values:undefined,range:[0,1]} });
  })()`);
  await sleep(500);
  const frames = await ev(`(async () => {
    const r=window.__renderer, layers=window.__depthLayers, all=layers.map(l=>l.obstacle), results=[];
    const read=async obstacles => {r.rebuildObstacles(window.__depthInputs(obstacles));return (await r.renderToPixels(640,400,1,1,r.getCameraPose())).data;};
    for (const position of [{x:0,y:1000,z:30},{x:2,y:1000,z:33},{x:300,y:700,z:400},{x:600,y:300,z:700}]) {
      r.setCameraPose({...r.getCameraPose(),position,target:{x:0,y:0,z:0},far:6000});
      const reference=await read([all[2],all[3]]), occluderOnly=await read([all[3]]);
      const forward=await read(all), reverse=await read([...all].reverse());
      let checked=0, wrong=0, reordered=0, occluder=0, hiddenOccluder=0;
      const mismatches={};
      for(let i=0;i<reference.length;i+=4) {
        // Check interiors: the reference road is green and the real nearer roof is magenta.
        const road=reference[i+1]>reference[i]+30 && reference[i+1]>reference[i+2]+30;
        const roof=occluderOnly[i]>occluderOnly[i+1]+30 && occluderOnly[i+2]>occluderOnly[i+1]+30;
        if(road){++checked;if([0,1,2].some(k=>Math.abs(reference[i+k]-forward[i+k])>2)){++wrong;const key=Array.from(forward.slice(i,i+3)).join(',');mismatches[key]=(mismatches[key]||0)+1;}}
        if(roof){++occluder;if([0,1,2].some(k=>Math.abs(occluderOnly[i+k]-forward[i+k])>2))++hiddenOccluder;}
        if((road||roof)&&[0,1,2].some(k=>Math.abs(forward[i+k]-reverse[i+k])>2))++reordered;
      }
      results.push({position,near:r.getCameraPose().near,checked,wrong,reordered,occluder,hiddenOccluder,mismatches});
    }
    r.rebuildObstacles(window.__depthInputs(all));
    r.setCameraPose({...r.getCameraPose(),position:{x:0,y:700,z:30},target:{x:0,y:0,z:0},far:6000});
    return results;
  })()`);
  for (const frame of frames)
    check('roads beat ground layers, real occluders remain visible, order is irrelevant', frame.checked>1000 && frame.wrong===0 && frame.reordered===0 && frame.occluder>10 && frame.hiddenOccluder===0, frame);

  const selected = () => ev('window.__depthLayers.map(l=>l.selected.peek())');
  const reset = () => ev('window.__depthLayers.forEach(l=>l.setSelected(-1))');
  const mouse = (type, x, y, button='none', buttons=0, clickCount=0) =>
    page.send('Input.dispatchMouseEvent', {type,x,y,button,buttons,clickCount});
  for (const [name,button,buttons,dx] of [['right click','right',2,0],['middle click','middle',4,0],['orbit','left',1,60],['pan','right',2,60]]) {
    await reset();
    const pose=await ev('window.__renderer.getCameraPose()');
    await mouse('mouseMoved',900,450);
    await mouse('mousePressed',900,450,button,buttons,1);
    check(name+' does not select on press',(await selected()).every(i=>i===-1));
    if(dx)await mouse('mouseMoved',900+dx,470,button,buttons);
    await mouse('mouseReleased',900+dx,dx?470:450,button,0,1);
    await sleep(100);
    check(name+' does not select on release',(await selected()).every(i=>i===-1));
    if(dx)check(name+' still moves camera',JSON.stringify(await ev('window.__renderer.getCameraPose()'))!==JSON.stringify(pose));
  }
  await reset();
  await mouse('mouseMoved',900,450);
  await mouse('mousePressed',900,450,'left',1,1);
  await mouse('mouseReleased',900,450,'left',0,1);
  await sleep(100);
  check('a stationary primary click selects one layer object',(await selected()).filter(i=>i>=0).length===1);
  await reset();
  for(const clickCount of [1,2]) {
    await mouse('mousePressed',900,450,'left',1,clickCount);
    await mouse('mouseReleased',900,450,'left',0,clickCount);
  }
  await sleep(200);
  check('an intentional double click still selects',(await selected()).filter(i=>i>=0).length===1);
  await reset();
  for(const clickCount of [1,2]) {
    await mouse('mousePressed',900,450,'left',1,clickCount);
    await mouse('mouseMoved',930,450,'left',1);
    await mouse('mouseMoved',900,450,'left',1);
    await mouse('mouseReleased',900,450,'left',0,clickCount);
  }
  await sleep(200);
  check('two navigation drags do not become double-click selection',(await selected()).every(i=>i===-1));
  const errors=logs.filter(l=>l.level==='exception'||/validation error|GPUValidationError/i.test(l.text));
  check('no browser exceptions or GPU validation errors',errors.length===0,errors);
  if(failures.length)throw new Error(failures.join('; '));
} finally {page?.close();await shutdown(browser);}
