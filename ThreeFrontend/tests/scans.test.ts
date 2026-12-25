import fs from 'fs';
import path from 'path';
import appstate from '../src/appstate';
import BinaryReader from '../src/helpers/BinaryReader';
import { ObstacleCategory } from '../src/helpers/ObstacleCategory';
import { EnvironmentLayer, describeLayer } from '../src/helpers/EnvironmentLayer';
import { activeOrigin, readOrigin, samePlace } from '../src/helpers/LayerSources';
import { Scan, Scans, scanName } from '../src/helpers/Scans';
import { srgbToLinear } from '../src/render/core/Color';

const fixture = (name: string) => new Uint8Array(fs.readFileSync(path.join(__dirname, '__fixtures__', name)));
const cityBytes = fixture('environment-layer.bin'), scanBytes = fixture('environment-scan.bin');
/** The same scan as another category, whose byte follows the version and the hash. */
const scanAs = (category: ObstacleCategory) => { const copy = scanBytes.slice(); copy[10] = category; return copy; };

function reset() {
    appstate.obstacles.value = [];
    appstate.layers.value = [];
    appstate.geoReference.value = undefined;
    appstate.facadeAlignment.value = undefined;
    appstate.showGuessed.value = false;
    for (const s of Object.values(appstate.layerSources)) { s.chosen.value = 'scan'; s.both.value = false; }
    for (const [category, s] of Object.entries(appstate.categorySwitches)) {
        s.visible.value = true;
        s.simulate.value = [ObstacleCategory.Building, ObstacleCategory.Tree].includes(Number(category));
    }
}

const answer = (bytes: Uint8Array) => ({ ok: true, status: 200, json: async () => ({}), arrayBuffer: async () => bytes.slice().buffer });

describe('a layer from a scan', () => {
    beforeEach(reset);

    test('brings a colour and flags for every vertex, after everything version 1 has', () => {
        const data = new BinaryReader(scanBytes).readEnvironmentLayer();
        expect([data.version, data.hash, data.category]).toEqual([2, '5ca1ab1e', ObstacleCategory.Building]);
        expect(data.objects.map(o => o.id)).toEqual(['094975', 'E2755_N340235']);
        expect(data.appearance).toHaveLength(4 * 16);
        expect([...data.appearance!.subarray(12, 16)]).toEqual([200, 103, 50, 3]);
        expect([...data.appearance!.subarray(32, 36)]).toEqual([0, 0, 0, 1]);
        expect(new BinaryReader(cityBytes).readEnvironmentLayer().appearance).toBeUndefined();
    });

    test('a truncated one is refused', () => {
        expect(() => new BinaryReader(scanBytes.subarray(0, scanBytes.length - 3)).readEnvironmentLayer()).toThrow(/incomplete/);
    });

    test('shows its own colours, and the category\'s where it has none', () => {
        const layer = appstate.addLayerFromBlob(scanBytes)!;
        const colors = layer.obstacle!.meshData!.colors!;
        expect(layer.isScan).toBe(true);
        expect(layer.obstacle!.vertexAlbedo).toBe(true);
        expect(colors[0]).toBeCloseTo(0.4 * srgbToLinear(200 / 255), 5);
        expect(colors[1]).toBeCloseTo(0.4 * srgbToLinear(100 / 255), 5);
        expect(colors[24]).toBeGreaterThan(0);
        expect(new EnvironmentLayer(new BinaryReader(cityBytes).readEnvironmentLayer(), cityBytes).isScan).toBe(false);
    });

    test('guessed parts are marked in place, and get their colour back', () => {
        const layer = appstate.addLayerFromBlob(scanBytes)!;
        const colors = layer.obstacle!.meshData!.colors!;
        const before = colors.slice(), revision = layer.obstacle!.colorRevision;
        appstate.setShowGuessed(true);
        const changed = [...Array(16).keys()].filter(v => [0, 1, 2].some(k => colors[3 * v + k] !== before[3 * v + k]));
        expect(changed).toEqual([3, 8, 9, 10, 11, 12, 13, 14, 15]);
        expect(layer.obstacle!.meshData!.colors).toBe(colors);
        expect(layer.obstacle!.colorRevision).toBeGreaterThan(revision);
        appstate.setShowGuessed(false);
        expect(colors).toEqual(before);
    });
});

describe('city data or scan', () => {
    beforeEach(() => {
        reset();
        (global as any).fetch = jest.fn().mockResolvedValue({ ok: false, status: 404, text: async () => '', json: async () => ({}) });
    });

    test('the only source counts whatever is chosen; of two the chosen one', () => {
        const city = appstate.addLayerFromBlob(cityBytes)!;
        expect(activeOrigin([city], ObstacleCategory.Building, 'scan')).toBe('city');
        const scan = appstate.addLayerFromBlob(scanBytes)!;
        expect(activeOrigin([city, scan], ObstacleCategory.Building, 'city')).toBe('city');
        expect(activeOrigin([city, scan], ObstacleCategory.Building, 'scan')).toBe('scan');
        expect(activeOrigin([city, EnvironmentLayer.missing({ ...describeLayer(scan) } as any)], ObstacleCategory.Building, 'scan')).toBe('city');
    });

    test('only one of them is simulated and drawn, and both are in the request', async () => {
        const city = appstate.addLayerFromBlob(cityBytes)!, scan = appstate.addLayerFromBlob(scanBytes)!;
        const simulated = () => (appstate as any).requestBody().Environment.map((e: any) => [e.Hash, e.Simulate]);
        const drawn = () => [city, scan].map(l => l.obstacle!.visible.peek());
        expect(simulated()).toEqual([[city.hash, false], [scan.hash, true]]);
        expect(drawn()).toEqual([false, true]);

        await appstate.chooseSource(ObstacleCategory.Building, 'city');
        expect(simulated()).toEqual([[city.hash, true], [scan.hash, false]]);
        expect(drawn()).toEqual([true, false]);

        appstate.showBothSources(ObstacleCategory.Building, true);
        expect(drawn()).toEqual([true, true]);
        expect(simulated()).toEqual([[city.hash, true], [scan.hash, false]]);

        appstate.setCategoryVisible(ObstacleCategory.Building, false);
        expect(drawn()).toEqual([false, false]);
    });

    test('taking the used one out puts the other in its place', () => {
        const city = appstate.addLayerFromBlob(cityBytes)!, scan = appstate.addLayerFromBlob(scanBytes)!;
        expect(city.obstacle!.visible.peek()).toBe(false);
        appstate.removeLayer(scan);
        expect(city.obstacle!.visible.peek()).toBe(true);
        expect((appstate as any).requestBody().Environment.map((e: any) => e.Simulate)).toEqual([true]);
    });

    test('ground is named with its kind for a scan, and only the used source is stood on', async () => {
        const city = appstate.addLayerFromBlob(cityBytes)!;
        appstate.addLayerFromBlob(scanBytes);
        appstate.addLayerFromBlob(scanAs(ObstacleCategory.Terrain));
        expect(appstate.groundHashes()).toEqual(['5ca1ab1e:terrain', '5ca1ab1e:buildings']);
        await appstate.chooseSource(ObstacleCategory.Building, 'city');
        expect(appstate.groundHashes()).toEqual(['5ca1ab1e:terrain', city.hash]);
    });

    test('a scan\'s area ends where the scan ends, a city model\'s fifty metres further', async () => {
        const city = appstate.addLayerFromBlob(cityBytes)!, scan = appstate.addLayerFromBlob(scanBytes)!;
        const e = scan.envelope, c = city.envelope;
        expect(appstate.buildingExtent()).toEqual([e[0], e[1], e[3], e[4]]);
        await appstate.chooseSource(ObstacleCategory.Building, 'city');
        expect(appstate.buildingExtent()).toEqual([c[0] - 50, c[1] - 50, c[3] + 50, c[4] + 50]);
    });

    test('a request without the choice gives it back, and the other source its own switch', () => {
        const city = appstate.addLayerFromBlob(cityBytes)!, scan = appstate.addLayerFromBlob(scanBytes)!;
        scan.simulate.value = false;
        expect(readOrigin([city, scan], ObstacleCategory.Building)).toBe('city');
        expect([city.simulate.peek(), scan.simulate.peek()]).toEqual([true, true]);
        city.simulate.value = false;
        expect(readOrigin([city, scan], ObstacleCategory.Building)).toBe('scan');
        expect(city.simulate.peek()).toBe(true);
        expect(readOrigin([city], ObstacleCategory.Building)).toBeUndefined();
    });

    test('a finished reconstruction loads what it has, and replaces an earlier one of the same place', async () => {
        const old = scanBytes.slice();
        const at = Buffer.from(old).indexOf('5ca1ab1e');
        old.set(Buffer.from('01d5ca9e'), at);
        appstate.addLayerFromBlob(cityBytes);
        appstate.addLayerFromBlob(old);
        const fetchMock = jest.fn().mockImplementation(async (url: string) =>
            url.includes('/report') ? { ok: true, status: 200, json: async () => ({ reconstruction: { buildings: 2, trees: 0, terrainTriangles: 9 } }) }
                : url.includes('/datasets') ? { ok: true, status: 200, json: async () => [] }
                    : answer(url.includes('kind=terrain') ? scanAs(ObstacleCategory.Terrain) : scanBytes));
        (global as any).fetch = fetchMock;
        expect(await appstate.openReconstruction('5ca1ab1e', 'scan')).toBe(true);
        expect(appstate.layers.peek().map(l => [l.hash.slice(0, 8), l.category])).toEqual([
            ['749b1d3b', ObstacleCategory.Building], ['5ca1ab1e', ObstacleCategory.Building], ['5ca1ab1e', ObstacleCategory.Terrain]]);
        const urls = fetchMock.mock.calls.map(c => String(c[0]));
        expect(urls.some(u => u.includes('kind=trees'))).toBe(false);
        expect(urls.some(u => u.includes('/environment/5ca1ab1e?kind=buildings'))).toBe(true);
        expect(appstate.originUsed(ObstacleCategory.Building)).toBe('scan');
        expect(appstate.environmentStatus.peek()).toBe('scan: 2 buildings, the ground.');
    });

    test('two layers show the same place when they share half of the smaller one', () => {
        expect(samePlace([0, 0, 0, 10, 10, 1], [4, 0, 0, 14, 10, 1])).toBe(true);
        expect(samePlace([0, 0, 0, 10, 10, 1], [6, 0, 0, 16, 10, 1])).toBe(false);
        expect(samePlace([0, 0, 0, 100, 100, 1], [10, 10, 0, 20, 20, 1])).toBe(true);
    });
});

describe('the scans on the server', () => {
    const scan = (state: string, more: Partial<Scan> = {}) => ({ id: 'a1', name: 'street', created: '', files: [], state, share: 0, seconds: 0, ...more }) as Scan;
    const listing = (list: unknown) => ({ ok: true, status: 200, json: async () => list, text: async () => JSON.stringify(list) });

    beforeEach(() => jest.useFakeTimers());
    afterEach(() => jest.useRealTimers());
    const settle = async () => { for (let i = 0; i < 12; ++i) await Promise.resolve(); };

    test('asks again while one is worked on, and hands over the result once', async () => {
        const states = [scan('running'), scan('running', { share: 0.5 }), scan('done', { result: 'beef' }), scan('done', { result: 'beef' })];
        const fetchMock = jest.fn().mockImplementation(async () => listing([states.shift()]));
        (global as any).fetch = fetchMock;
        const finished = jest.fn();
        const scans = new Scans('http://server/scans', finished);
        await scans.refresh();
        for (let i = 0; i < 5; ++i) { jest.advanceTimersByTime(1000); await settle(); }
        expect(fetchMock).toHaveBeenCalledTimes(3);
        expect(finished).toHaveBeenCalledTimes(1);
        expect(finished.mock.calls[0][0].result).toBe('beef');
        await scans.refresh();
        expect(finished).toHaveBeenCalledTimes(1);
    });

    test('a scan that is done at once is handed over too', async () => {
        const replies = [listing([scan('open')]), listing(scan('waiting')), listing([scan('done', { result: 'beef' })])];
        const fetchMock = jest.fn().mockImplementation(async () => replies.shift());
        (global as any).fetch = fetchMock;
        const finished = jest.fn();
        const scans = new Scans('http://server/scans', finished);
        await scans.refresh();
        await scans.start(scans.list.peek()[0], { crs: 'EPSG:31256' });
        expect(String(fetchMock.mock.calls[1][0])).toBe('http://server/scans/a1/start');
        expect(JSON.parse(fetchMock.mock.calls[1][1].body)).toEqual({ crs: 'EPSG:31256' });
        expect(finished).toHaveBeenCalledTimes(1);
    });

    test('a refusal is shown in the server\'s words, an old server by name', async () => {
        const scans = new Scans('http://server/scans', jest.fn());
        const replies: any[] = [{ ok: false, status: 400, text: async () => 'The scan has no points.' }, listing([scan('open')])];
        (global as any).fetch = jest.fn().mockImplementation(async () => replies.shift());
        await scans.start(scan('open'), {});
        expect(scans.status.peek()).toBe('The scan has no points.');
        replies.push({ ok: false, status: 404, text: async () => '' }, { ok: false, status: 404, text: async () => '' });
        await scans.start(scan('open'), {});
        expect(scans.status.peek()).toMatch(/older build/);
    });

    test('a scan is named after its cloud, not after what came with it', () => {
        expect(scanName([{ name: 'cameras.txt' }, { name: 'frame.json' }, { name: 'IMG_1.JPG' }, { name: 'Favoritenstrasse 2026.laz' }])).toBe('Favoritenstrasse 2026');
        expect(scanName([{ name: 'points.txt' }])).toBe('points');
    });
});
