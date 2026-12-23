import fs from 'fs';
import path from 'path';
import appstate from '../src/appstate';
import BinaryReader from '../src/helpers/BinaryReader';
import { Obstacle } from '../src/helpers/Obstacle';
import { ObstacleCategory } from '../src/helpers/ObstacleCategory';
import {
    EnvironmentLayer, cutoutInScene, describeLayer, describeWithCutout, moveCutout, obstacleName, sourceToScene, toScene,
} from '../src/helpers/EnvironmentLayer';
import { DEFAULT_FRAME, fromFile, readFrame } from '../src/helpers/FieldModel';
import { Seed } from '../src/helpers/Seed';
import { FacadeAlignment, facadeShape, readSiteReference } from '../src/helpers/FacadeAlignment';
import { createMat4 } from '../src/render/core/Mat4';
import { obstacleMappingGeometry } from '../src/render/core/ObstacleMappingGeometry';
import { groupBounds, pickGroup } from '../src/render/core/GroupPicker';
import { Clicks, applyPick } from '../src/render/core/Picking';

const bytes = new Uint8Array(fs.readFileSync(path.join(__dirname, '__fixtures__', 'environment-layer.bin')));
const decode = () => new BinaryReader(bytes).readEnvironmentLayer();
const treeBytes = new Uint8Array(fs.readFileSync(path.join(__dirname, '__fixtures__', 'environment-trees.bin')));
const surfaceBytes = new Uint8Array(fs.readFileSync(path.join(__dirname, '__fixtures__', 'environment-surfaces.bin')));
const roadBytes = (() => { const copy = surfaceBytes.slice(); copy[6] = ObstacleCategory.Road; return copy; })();

function reset() {
    appstate.obstacles.value = [];
    appstate.layers.value = [];
    appstate.geoReference.value = undefined;
    appstate.environmentStatus.value = '';
    for (const [category, s] of Object.entries(appstate.categorySwitches)) {
        s.visible.value = true;
        s.simulate.value = ![ObstacleCategory.Terrain, ObstacleCategory.Road, ObstacleCategory.Surface, ObstacleCategory.Reconstruction].includes(Number(category));
    }
}

const layerCalls = (mock: jest.Mock) => mock.mock.calls.filter(c => !String(c[0]).includes('/report'));

describe('environment layer blob', () => {
    test('decodes what the C# serializer wrote', () => {
        const data = decode();
        expect(data.version).toBe(1);
        expect(data.hash).toMatch(/^749b1d3b24d28a75[0-9a-f]{48}$/);
        expect(data.category).toBe(ObstacleCategory.Building);
        expect(data.crs).toBe('urn:ogc:def:crs,crs:EPSG::31256');
        expect([data.anchorE, data.anchorN, data.anchorH]).toEqual([2735, 340225, 18]);
        expect(data.envelope).toEqual([2700, 340200, 16, 2770, 340250, 38]);
        expect(data.latitude).toBeCloseTo(48.200428, 5);
        expect(data.longitude).toBeCloseTo(16.368927, 5);
        expect(data.positions.length).toBe(20 * 3);
        expect(data.indices.length).toBe(30 * 3);
        expect(data.objects.map(o => o.id)).toEqual(['A001', 'B002']);
    });

    test('objects own contiguous vertex and index ranges, ordered wall, roof, ground', () => {
        const [a, b] = decode().objects;
        expect(a).toMatchObject({ vertexFirst: 0, vertexCount: 8, indexFirst: 0, indexCounts: [24, 6, 6, 0], roofType: 'FLACHDACH', parts: 1 });
        expect(a.height).toBeCloseTo(12.5, 5);
        expect(a.groundHeight).toBe(16);
        expect(b).toMatchObject({ vertexFirst: 8, vertexCount: 12, indexFirst: 36, indexCounts: [24, 24, 6, 0], roofType: 'SATTELDACH' });
        expect(b.height).toBeCloseTo(20, 5);
    });

    test('positions are scene axes relative to the anchor', () => {
        const data = decode();
        let minX = Infinity, maxX = -Infinity, minY = Infinity, maxY = -Infinity, minZ = Infinity, maxZ = -Infinity;
        for (let i = 0; i < data.positions.length; i += 3) {
            minX = Math.min(minX, data.positions[i]); maxX = Math.max(maxX, data.positions[i]);
            minY = Math.min(minY, data.positions[i + 1]); maxY = Math.max(maxY, data.positions[i + 1]);
            minZ = Math.min(minZ, data.positions[i + 2]); maxZ = Math.max(maxZ, data.positions[i + 2]);
        }
        expect([minX, maxX]).toEqual([2700 - 2735, 2770 - 2735]);
        expect([minY, maxY]).toEqual([16 - 18, 38 - 18]);
        expect([minZ, maxZ]).toEqual([-(340250 - 340225), -(340200 - 340225)]);
    });
});

describe('EnvironmentLayer', () => {
    beforeEach(reset);

    test('builds one mesh with a group per object, named like the server names its obstacles', () => {
        const layer = new EnvironmentLayer(decode(), bytes);
        const o = layer.obstacle!;
        expect(o.type.peek()).toBe('mesh');
        expect(o.category).toBe(ObstacleCategory.Building);
        expect(o.layer).toBe(layer);
        expect(o.groups!.map(g => g.name)).toEqual(['Building_A001', 'Building_B002']);
        expect(obstacleName(ObstacleCategory.Building, 'A001')).toBe('Building_A001');
        expect(o.groups![1]).toMatchObject({ vertexFirst: 8, vertexCount: 12, indexFirst: 36, indexCount: 54 });
    });

    test('place offsets the mesh from the scene origin', () => {
        const layer = new EnvironmentLayer(decode());
        layer.place({ crs: '', originE: 2700, originN: 340200, originH: 16 });
        const o = layer.obstacle!;
        expect([o.px.peek(), o.py.peek(), o.pz.peek()]).toEqual([35, 2, -25]);
        layer.place(undefined);
        expect([o.px.peek(), o.py.peek(), o.pz.peek()]).toEqual([0, 0, -0]);
    });

    test('a rotated origin places every vertex where the server puts it', () => {
        const data = decode();
        const layer = new EnvironmentLayer(data);
        const origin = { crs: '', originE: 2712.5, originN: 340190.25, originH: 15, rotation: 60.13 };
        layer.place(origin);
        const o = layer.obstacle!;
        const m = o.writeModel(createMat4());
        const turn = origin.rotation * Math.PI / 180;
        for (let v = 0; v < data.positions.length / 3; ++v) {
            const x = data.positions[3 * v], y = data.positions[3 * v + 1], z = data.positions[3 * v + 2];
            const world = [m[0] * x + m[4] * y + m[8] * z + m[12], m[1] * x + m[5] * y + m[9] * z + m[13], m[2] * x + m[6] * y + m[10] * z + m[14]];
            const east = data.anchorE + x - origin.originE, north = data.anchorN - z - origin.originN;
            const expected = toScene(east, north, turn);
            expect(world[0]).toBeCloseTo(expected.x, 4);
            expect(world[1]).toBeCloseTo(data.anchorH + y - origin.originH, 4);
            expect(world[2]).toBeCloseTo(expected.z, 4);
        }
        layer.place({ ...origin, rotation: 0 });
        expect(o.writeModel(createMat4()).slice(0, 12)).toEqual(new Float32Array([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0]));
    });

    test('picking on a rotated layer finds the object under the ray', () => {
        const data = decode();
        const layer = new EnvironmentLayer(data);
        layer.place({ crs: '', originE: data.anchorE, originN: data.anchorN, originH: data.anchorH, rotation: 90 });
        const o = layer.obstacle!;
        const box = groupBounds(o.meshData!, o.groups!, 1);
        const cx = (box.min.x + box.max.x) / 2, cz = (box.min.z + box.max.z) / 2;
        const world = { x: cz, z: -cx };
        appstate.layers.value = [layer];
        appstate.obstacles.value = [o];
        applyPick({ type: 'obstacle', obstacle: o }, Clicks.Click, { o: { x: world.x, y: box.max.y + 50, z: world.z }, d: { x: 0, y: -1, z: 0 } });
        expect(layer.selected.peek()).toBe(1);
    });

    test('hiding, facade and highlights reach the mesh', () => {
        const layer = new EnvironmentLayer(decode());
        const o = layer.obstacle!;
        const display = o.display.peek();
        layer.objects[1].visible.value = false;
        layer.touch();
        expect(Array.from(o.groupHidden!)).toEqual([0, 1]);
        expect(o.groupHiddenRevision).toBe(1);
        expect(o.display.peek()).toBeGreaterThan(display);

        layer.setFacade(layer.objects[0], true);
        expect(layer.objects[0].simulate.peek()).toBe(false);
        expect(layer.excludedIds()).toEqual(['A001']);
        expect(layer.facadeIds()).toEqual(['A001']);
        expect(o.groupHighlights.map(x => x.group)).toEqual([0]);

        layer.setHovered(1);
        expect(o.groupHighlights.map(x => x.group)).toEqual([0]);
        layer.setSelected(0);
        expect(o.groupHighlights.map(x => x.group)).toEqual([0, 0]);

        layer.visible.value = false;
        layer.touch();
        expect(o.visible.peek()).toBe(false);
        expect(describeLayer(layer)).toMatchObject({ kind: 'buildings', visible: false, hidden: ['B002'], excluded: ['A001'], facade: ['A001'] });
    });
});

describe('layout with hidden objects', () => {
    test('hidden groups move past the drawn range and report where every group went', () => {
        const layer = new EnvironmentLayer(decode());
        const o = layer.obstacle!;
        const hidden = new Uint8Array([1, 0]);
        const layout = obstacleMappingGeometry(o.meshData!, o.groups!, undefined, hidden, 1);
        expect(layout.contextCount).toBe(54);
        expect(layout.measuredCount).toBe(0);
        expect(Array.from(layout.groupFirst)).toEqual([54, 0]);
        expect(Array.from(layout.mesh.indices.slice(0, 54))).toEqual(Array.from(o.meshData!.indices.slice(36, 90)));
        expect(Array.from(layout.mesh.indices.slice(54))).toEqual(Array.from(o.meshData!.indices.slice(0, 36)));
        expect(layout.mesh.positions).toBe(o.meshData!.positions);

        const version = layout.version;
        expect(obstacleMappingGeometry(o.meshData!, o.groups!, undefined, hidden, 1)).toBe(layout);
        expect(layout.version).toBe(version);
        hidden[0] = 0;
        obstacleMappingGeometry(o.meshData!, o.groups!, undefined, hidden, 2);
        expect(layout.version).toBe(version + 1);
        expect(layout.contextCount).toBe(90);
        expect(layout.mesh.indices).toEqual(o.meshData!.indices);
    });

    test('measured and hidden combine into three ranges', () => {
        const layer = new EnvironmentLayer(decode());
        const o = layer.obstacle!;
        const layout = obstacleMappingGeometry(o.meshData!, o.groups!, new Map([['Building_A001', 1], ['Building_B002', 2]]), new Uint8Array([0, 1]), 1);
        expect([layout.contextCount, layout.measuredCount]).toEqual([0, 36]);
        expect(Array.from(layout.groupFirst)).toEqual([0, 36]);
    });
});

describe('group picking', () => {
    beforeEach(reset);

    const down = (x: number, z: number) => ({ o: { x, y: 100, z }, d: { x: 0, y: -1, z: 0 } });

    test('a ray resolves to the object it hits first', () => {
        const layer = new EnvironmentLayer(decode());
        const o = layer.obstacle!;
        expect(pickGroup(o.meshData!, o.groups!, down(-25, 20))).toMatchObject({ group: 0 });
        expect(pickGroup(o.meshData!, o.groups!, down(10, -5))?.group).toBe(1);
        expect(pickGroup(o.meshData!, o.groups!, down(10, -5))?.t).toBeCloseTo(80, 4);
        expect(pickGroup(o.meshData!, o.groups!, down(0, 0))).toBeUndefined();
        expect(pickGroup(o.meshData!, o.groups!, down(10, -5), new Uint8Array([0, 1]))).toBeUndefined();
        expect(groupBounds(o.meshData!, o.groups!, 0)).toEqual({ min: { x: -35, y: -2, z: 15 }, max: { x: -15, y: 10.5, z: 25 } });
    });

    test('the roof hole lets the ray through to the ground slab', () => {
        const layer = new EnvironmentLayer(decode());
        const o = layer.obstacle!;
        expect(pickGroup(o.meshData!, o.groups!, down(20, -10))?.t).toBeCloseTo(100, 4);
    });

    test('applyPick hovers and selects objects of a layer, not the layer', () => {
        const layer = appstate.addLayerFromBlob(bytes)!;
        const o = layer.obstacle!;
        appstate.setGeoReference({ crs: layer.crs, originE: 2735, originN: 340225, originH: 18 });
        applyPick({ type: 'obstacle', obstacle: o }, Clicks.None, down(10, -5));
        expect(layer.hovered.peek()).toBe(1);
        expect(o.state.peek()).toBe('none');
        applyPick({ type: 'obstacle', obstacle: o }, Clicks.Down, down(-25, 20));
        expect(layer.selected.peek()).toBe(-1);
        applyPick({ type: 'obstacle', obstacle: o }, Clicks.Up, down(-25, 20));
        expect(layer.selected.peek()).toBe(-1);
        applyPick({ type: 'obstacle', obstacle: o }, Clicks.Click, down(-25, 20));
        expect(layer.selected.peek()).toBe(0);
        applyPick(undefined, Clicks.None, down(0, 0));
        expect(layer.hovered.peek()).toBe(-1);
        expect(layer.selected.peek()).toBe(0);
    });
});

describe('deselecting', () => {
    beforeEach(reset);

    test('clicking the selected object again, a double click elsewhere, or Escape clears the selection', () => {
        const layer = appstate.addLayerFromBlob(bytes)!;
        const o = layer.obstacle!;
        const box = groupBounds(o.meshData!, o.groups!, 0);
        const cx = (box.min.x + box.max.x) / 2 + o.px.peek(), cz = (box.min.z + box.max.z) / 2 + o.pz.peek();
        const ray = { o: { x: cx, y: 500, z: cz }, d: { x: 0, y: -1, z: 0 } };
        applyPick({ type: 'obstacle', obstacle: o }, Clicks.Click, ray);
        expect(layer.selected.peek()).toBe(0);
        applyPick({ type: 'obstacle', obstacle: o }, Clicks.Click, ray);
        expect(layer.selected.peek()).toBe(-1);
        applyPick({ type: 'obstacle', obstacle: o }, Clicks.Click, ray);
        applyPick(undefined, Clicks.Double, ray);
        expect(layer.selected.peek()).toBe(-1);
        applyPick({ type: 'obstacle', obstacle: o }, Clicks.Click, ray);
        window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
        expect(layer.selected.peek()).toBe(-1);
    });
});

describe('appstate environment', () => {
    beforeEach(reset);

    test('the first layer fixes the origin and the site', () => {
        appstate.azimuthBase.value = 30;
        appstate.azimuthOffset.value = 0;
        const layer = appstate.addLayerFromBlob(bytes)!;
        expect(appstate.geoReference.peek()).toEqual({ crs: layer.crs, originE: 2735, originN: 340225, originH: 18 });
        expect(appstate.latitude.peek()).toBeCloseTo(48.200428, 5);
        expect(appstate.longitude.peek()).toBeCloseTo(16.368927, 5);
        expect(appstate.altitude.peek()).toBeCloseTo(18 + 156.68, 5);
        expect(appstate.azimuth.peek()).toBe(0);
        expect(appstate.obstacles.peek()).toEqual([layer.obstacle]);
    });

    test('the same dataset again replaces its layer and keeps its switches', () => {
        const first = appstate.addLayerFromBlob(bytes)!;
        first.objects[1].visible.value = false;
        first.touch();
        const second = appstate.addLayerFromBlob(bytes)!;
        expect(appstate.layers.peek()).toEqual([second]);
        expect(appstate.obstacles.peek()).toEqual([second.obstacle]);
        expect(second.objects[1].visible.peek()).toBe(false);
    });

    test('a new facade replaces the facade and leaves layers and primitives alone', () => {
        const layer = appstate.addLayerFromBlob(bytes)!;
        const wall = new Obstacle('wall', 1, 0, 1, 0, 0, 2, 2, 0.2, new Float32Array(0), []);
        const facade = new Obstacle('mesh', 0, 0, 0, 0, 0, 0, 0, 0, new Float32Array([0, 0, 0, 1, 0, 0, 0, 1, 0]), [0, 1, 2]);
        facade.category = ObstacleCategory.Facade;
        appstate.obstacles.value = [...appstate.obstacles.peek(), wall, facade];
        const kept = appstate.obstacles.peek().filter(x => x.category !== ObstacleCategory.Facade);
        expect(kept).toEqual([layer.obstacle, wall]);
    });

    test('the request names layers by hash and keeps their meshes out of Obstacles', () => {
        const layer = appstate.addLayerFromBlob(bytes)!;
        layer.setFacade(layer.objects[1], true);
        appstate.obstacles.value = [...appstate.obstacles.peek(), new Obstacle('wall', 1, 0, 1, 0, 0, 2, 2, 0.2, new Float32Array(0), [])];
        const request = (appstate as any).requestBody();
        expect(request.Obstacles.map((o: any) => o.T)).toEqual(['wall']);
        expect(request.GeoReference).toEqual({ Crs: layer.crs, OriginE: 2735, OriginN: 340225, OriginH: 18, Rotation: 0 });
        expect(request.Environment).toEqual([{ Hash: layer.hash, Kind: 'buildings', Name: layer.name, Simulate: true, Excluded: ['B002'], FacadeBuildings: ['B002'], Extent: null, Ground: null }]);
    });

    test('moving the origin to an object recentres the layer and moves the far plane only when needed', () => {
        const layer = appstate.addLayerFromBlob(bytes)!;
        appstate.setOriginToObject(layer, layer.objects[0]);
        expect(appstate.geoReference.peek()).toMatchObject({ originE: 2710, originN: 340205, originH: 16 });
        expect([layer.obstacle!.px.peek(), layer.obstacle!.py.peek(), layer.obstacle!.pz.peek()]).toEqual([25, 2, -20]);
        expect(appstate.cameraFar.peek()).toBe(500);
        appstate.removeLayer(layer);
        expect(appstate.geoReference.peek()).toBeUndefined();
        expect(appstate.obstacles.peek()).toEqual([]);
    });

    test('restoring a request brings layers back from blobs and marks the rest missing', async () => {
        const hash = new BinaryReader(bytes).readEnvironmentLayer().hash;
        const fetchMock = jest.fn().mockResolvedValue({ ok: false, status: 404 });
        (global as any).fetch = fetchMock;
        appstate.latitude.value = 10;
        await appstate.restoreEnvironment(
            { Crs: 'EPSG:31256', OriginE: 2700, OriginN: 340200, OriginH: 16 },
            [{ Hash: hash, Kind: 'buildings', Name: 'a.gml', Simulate: false, Excluded: ['A001'], FacadeBuildings: [] },
             { Hash: 'feedbeef', Kind: 'buildings', Name: 'gone.gml' }],
            new Map([[hash, bytes]]));
        const [found, gone] = appstate.layers.peek();
        expect(found.isMissing).toBe(false);
        expect(found.simulate.peek()).toBe(false);
        expect(found.excludedIds()).toEqual(['A001']);
        expect(found.obstacle!.px.peek()).toBe(35);
        expect(gone.isMissing).toBe(true);
        expect(gone.name).toBe('gone.gml');
        expect(layerCalls(fetchMock)).toHaveLength(1);
        expect(appstate.latitude.peek()).toBe(10);
    });
});

describe('trees and terrain', () => {
    beforeEach(reset);

    test('a tree layer decodes as trees with their species', () => {
        const data = new BinaryReader(treeBytes).readEnvironmentLayer();
        expect(data.category).toBe(ObstacleCategory.Tree);
        expect(data.objects.map(o => o.id)).toEqual(['377470', '5671', '5670']);
        expect(data.objects[1].roofType).toBe('Acer platanoides (Spitzahorn)');
        expect(data.objects[1].height).toBe(13);
        expect(data.objects.every(o => o.indexCounts[3] === 276 && o.indexCounts[0] === 0)).toBe(true);
        const layer = new EnvironmentLayer(data);
        expect(layer.obstacle!.groups!.map(g => g.name)).toEqual(['Tree_377470', 'Tree_5671', 'Tree_5670']);
    });

    test('trees are coloured per vertex: brown trunks, green crowns lighter at the top', () => {
        const layer = new EnvironmentLayer(new BinaryReader(treeBytes).readEnvironmentLayer());
        const o = layer.obstacle!;
        expect(o.vertexAlbedo).toBe(true);
        const c = o.meshData!.colors!;
        const rgb = (v: number) => [c[3 * v], c[3 * v + 1], c[3 * v + 2]];
        const g = o.groups![1];
        const [tr, tg, tb] = rgb(g.vertexFirst);
        expect(tr).toBeGreaterThan(tg);
        expect(tg).toBeGreaterThan(tb);
        const crown = Array.from({ length: g.vertexCount - 12 }, (_, i) => g.vertexFirst + 12 + i);
        expect(crown.every(v => { const [r, gg, b] = rgb(v); return gg > r && gg > b; })).toBe(true);
        const y = (v: number) => o.meshData!.positions[3 * v + 1];
        const top = crown.reduce((a, v) => y(v) > y(a) ? v : a), bottom = crown.reduce((a, v) => y(v) < y(a) ? v : a);
        expect(rgb(top)[1]).toBeGreaterThan(rgb(bottom)[1]);
        expect(new EnvironmentLayer(decode()).obstacle!.vertexAlbedo).toBe(false);
    });

    test('defaults: buildings and trees simulated, terrain shown but not simulated', () => {
        const s = appstate.categorySwitches;
        expect([s[ObstacleCategory.Building].simulate.peek(), s[ObstacleCategory.Tree].simulate.peek(), s[ObstacleCategory.Terrain].simulate.peek()])
            .toEqual([true, true, false]);
        expect([s[ObstacleCategory.Building].visible.peek(), s[ObstacleCategory.Tree].visible.peek(), s[ObstacleCategory.Terrain].visible.peek()])
            .toEqual([true, true, true]);
    });

    test('trees need buildings to be cut to', async () => {
        const fetchMock = jest.fn();
        (global as any).fetch = fetchMock;
        await appstate.uploadEnvironment(new File([treeBytes], 'trees.json'), 'trees');
        expect(fetchMock).not.toHaveBeenCalled();
        expect(appstate.environmentStatus.peek()).toMatch(/buildings first/);
    });

    test('an upload carries the buildings extent, the ground and the crs', async () => {
        const buildings = appstate.addLayerFromBlob(bytes)!;
        const fetchMock = jest.fn().mockResolvedValue({ ok: true, status: 200, arrayBuffer: async () => treeBytes.slice().buffer, json: async () => ({}) });
        (global as any).fetch = fetchMock;
        await appstate.uploadEnvironment(new File([treeBytes], 'trees.json'), 'trees');
        const url = String(layerCalls(fetchMock)[0][0]);
        const e = buildings.envelope;
        expect(url).toContain(`kind=trees`);
        expect(url).toContain(`extent=${[e[0] - 50, e[1] - 50, e[3] + 50, e[4] + 50].map(v => Math.round(v * 100) / 100).join(',')}`);
        expect(url).toContain(`ground=${buildings.hash}`);
        expect(url).toContain(`crs=${encodeURIComponent(buildings.crs)}`);
        const trees = appstate.layers.peek().find(l => l.category === ObstacleCategory.Tree)!;
        expect(trees.ground).toEqual([buildings.hash]);
        expect(describeLayer(trees).extent).toEqual(trees.extent);
    });

    test('category switches reach the request and the drawing', () => {
        appstate.addLayerFromBlob(bytes);
        const trees = appstate.addLayerFromBlob(treeBytes, undefined, { extent: [1, 2, 3, 4], ground: ['g'] })!;
        appstate.categorySwitches[ObstacleCategory.Tree].simulate.value = false;
        const request = (appstate as any).requestBody();
        const entry = request.Environment.find((x: any) => x.Hash === trees.hash);
        expect(entry).toMatchObject({ Kind: 'trees', Simulate: false, Extent: [1, 2, 3, 4], Ground: ['g'] });
        expect(request.Environment.find((x: any) => x.Kind === 'buildings').Simulate).toBe(true);

        appstate.setCategoryVisible(ObstacleCategory.Tree, false);
        expect(trees.obstacle!.visible.peek()).toBe(false);
        const again = appstate.addLayerFromBlob(treeBytes)!;
        expect(again.obstacle!.visible.peek()).toBe(false);
        appstate.setCategoryVisible(ObstacleCategory.Tree, true);
        expect(again.obstacle!.visible.peek()).toBe(true);
    });

    test('new terrain puts the trees on it, keeping their switches', async () => {
        const buildings = appstate.addLayerFromBlob(bytes)!;
        const trees = appstate.addLayerFromBlob(treeBytes, undefined, { extent: [1, 2, 3, 4], ground: [buildings.hash] })!;
        trees.objects[0].visible.value = false;
        trees.touch();
        appstate.layers.value = [...appstate.layers.peek(), { category: ObstacleCategory.Terrain, hash: 'terrainhash', isMissing: false } as any];
        const fetchMock = jest.fn().mockResolvedValue({ ok: true, status: 200, arrayBuffer: async () => treeBytes.slice().buffer, json: async () => ({}) });
        (global as any).fetch = fetchMock;
        await appstate.refreshGrounded();
        const calls = layerCalls(fetchMock);
        expect(calls).toHaveLength(1);
        expect(String(calls[0][0])).toContain(`ground=terrainhash,${buildings.hash}`);
        expect(String(calls[0][0])).toContain('extent=1,2,3,4');
        const moved = appstate.layers.peek().find(l => l.category === ObstacleCategory.Tree)!;
        expect(moved).not.toBe(trees);
        expect(moved.ground).toEqual(['terrainhash', buildings.hash]);
        expect(moved.objects[0].visible.peek()).toBe(false);
        await appstate.refreshGrounded();
        expect(layerCalls(fetchMock)).toHaveLength(1);
    });
});

describe('facade alignment', () => {
    test('the facade shape is its extent along X and its dominant plane facing +Z', () => {
        const positions = new Float32Array([
            0, 0, 0.2, 10, 0, 0.2, 10, 5, 0.2, 0, 5, 0.2,
            2, 1, 0.5, 3, 1, 0.5, 3, 2, 0.5,
            -0.5, 0, -0.1, -0.5, 5, -0.1, -0.5, 0, 0.2,
        ]);
        const indices = [0, 1, 2, 0, 2, 3, 4, 5, 6, 7, 8, 9];
        const shape = facadeShape(positions, indices)!;
        expect(shape).toMatchObject({ minX: -0.5, maxX: 10, minY: 0, maxY: 5, maxZ: 0.5 });
        expect(shape.planeZ).toBeCloseTo(0.2, 6);
        expect(shape.minZ).toBeCloseTo(-0.1, 6);
        expect(facadeShape(new Float32Array([0, 0, 0, 1, 0, 0, 0, 0, 1]), [0, 1, 2])).toBeUndefined();
    });

    test('a site reference gives position and facing', () => {
        expect(readSiteReference({ buildingInfo: { name: 'Favoritenstrasse 11' }, georeference: { latitude: 48.19, longitude: 16.37, azimuthDegrees: 254.6 } }))
            .toEqual({ latitude: 48.19, longitude: 16.37, facing: 254.6, label: 'Favoritenstrasse 11' });
        expect(readSiteReference({ georeference: { latitude: 'x' } })).toBeUndefined();
    });

    test('the server answer is read in either casing', () => {
        const camel = FacadeAlignment.from({ geoReference: { crs: 'EPSG:31256', originE: 2793.841, originN: 339629.645, originH: 18.63, rotation: 60.13 }, buildingId: '094975', wallFacing: 240.13, hintDistance: -1.06 });
        const pascal = FacadeAlignment.from({ GeoReference: { Crs: 'EPSG:31256', OriginE: 2793.841, OriginN: 339629.645, OriginH: 18.63, Rotation: 60.13 }, BuildingId: '094975', WallFacing: 240.13, HintDistance: -1.06 });
        expect(pascal).toEqual(camel);
        expect(camel.geoReference.rotation).toBe(60.13);
        expect(camel.facingError).toBeUndefined();
        expect(() => FacadeAlignment.from({})).toThrow();
    });
});

describe('roads and surfaces', () => {
    beforeEach(reset);

    test('a surface layer carries its classes and colours them per vertex', () => {
        const data = new BinaryReader(surfaceBytes).readEnvironmentLayer();
        expect(data.category).toBe(ObstacleCategory.Surface);
        expect(data.hash).toBe('f00d');
        expect(data.objects.map(o => o.id)).toEqual(['Befestigte Fläche', 'Grünfläche']);
        const layer = new EnvironmentLayer(data);
        const o = layer.obstacle!;
        expect(o.vertexAlbedo).toBe(true);
        expect(o.groups!.map(g => g.name)).toEqual(['Surface_Befestigte Fläche', 'Surface_Grünfläche']);
        const c = o.meshData!.colors!;
        const paved = o.groups![0].vertexFirst, green = o.groups![1].vertexFirst;
        expect(c[3 * green + 1]).toBeGreaterThan(c[3 * green]);
        expect(c[3 * paved]).toBeGreaterThan(c[3 * paved + 1]);
        layer.sync();
        expect(o.groupHighlights).toEqual([]);
        layer.setHovered(1);
        expect(o.groupHighlights.map(h => h.group)).toEqual([1]);
    });

    test('roads and surfaces of one file are two layers', () => {
        appstate.addLayerFromBlob(bytes);
        const roads = appstate.addLayerFromBlob(roadBytes)!;
        const surfaces = appstate.addLayerFromBlob(surfaceBytes)!;
        expect(roads.hash).toBe(surfaces.hash);
        expect(appstate.layers.peek().filter(l => l.hash === 'f00d').map(l => l.category)).toEqual([ObstacleCategory.Road, ObstacleCategory.Surface]);
        const request = (appstate as any).requestBody();
        expect(request.Environment.filter((e: any) => e.Hash === 'f00d').map((e: any) => [e.Kind, e.Simulate])).toEqual([['roads', false], ['surfaces', false]]);
        appstate.addLayerFromBlob(surfaceBytes);
        expect(appstate.layers.peek().filter(l => l.hash === 'f00d')).toHaveLength(2);
    });

    test('one FMZK drop brings roads and surfaces, both on the ground', async () => {
        const buildings = appstate.addLayerFromBlob(bytes)!;
        const fetchMock = jest.fn().mockImplementation(async (url: string) => ({
            ok: true, status: 200, json: async () => ({}),
            arrayBuffer: async () => (url.includes('kind=surfaces') ? surfaceBytes : roadBytes).slice().buffer,
        }));
        (global as any).fetch = fetchMock;
        await appstate.uploadEnvironment(new File([roadBytes], 'fmzk.zip'), 'roads');
        const urls = layerCalls(fetchMock).map(c => String(c[0]));
        expect(urls[0]).toContain('kind=roads');
        expect(urls[0]).toContain(`ground=${buildings.hash}`);
        expect(urls[1]).toContain('/environment/f00d?kind=surfaces');
        expect(urls[1]).toContain(`ground=${buildings.hash}`);
        const fmzk = appstate.layers.peek().filter(l => l.hash === 'f00d');
        expect(fmzk.map(l => l.category)).toEqual([ObstacleCategory.Road, ObstacleCategory.Surface]);
        expect(fmzk.every(l => l.ground?.[0] === buildings.hash && !!l.extent)).toBe(true);
    });
});

describe('placed meshes and the facade cut-out', () => {
    beforeEach(reset);

    const origin = { crs: 'urn:ogc:def:crs,crs:EPSG::31256', originE: 2793.841, originN: 339629.645, originH: 18.63, rotation: 60.13 };
    //a quarter turn about the vertical after y-up became z-up, and centimetres
    const placement = {
        crs: 'EPSG:31256', pivotSource: [100, 200, -300], pivotTarget: [2750, 339750, 48], scale: 0.01,
        rotation: [0, 0, 1, 1, 0, 0, 0, 1, 0],
    };
    const cutout = { e: 2802.462, n: 339613.35, bearing: 240.13, width: 37.739, depth: 1.933, bottom: 23.122, top: 30.803 };

    test('the matrix for a renderer equals placing on the map and then in the scene', () => {
        const { pivot, matrix: m } = sourceToScene(placement, origin)!;
        const turn = origin.rotation * Math.PI / 180;
        for (const p of [[0, 0, 0], [12345, -678, 910], [-40000, 3000, 25000]]) {
            const d = p.map((v, i) => v - placement.pivotSource[i]), r = placement.rotation;
            const map = [0, 1, 2].map(i => placement.pivotTarget[i] + placement.scale * (r[3 * i] * d[0] + r[3 * i + 1] * d[1] + r[3 * i + 2] * d[2]));
            const flat = toScene(map[0] - origin.originE, map[1] - origin.originN, turn);
            const q = p.map((v, i) => v - pivot[i]);
            const scene = [0, 1, 2].map(i => m[i] * q[0] + m[4 + i] * q[1] + m[8 + i] * q[2] + m[12 + i]);
            expect(scene[0]).toBeCloseTo(flat.x, 8);
            expect(scene[1]).toBeCloseTo(map[2] - origin.originH, 8);
            expect(scene[2]).toBeCloseTo(flat.z, 8);
        }
        expect(sourceToScene({ ...placement, crs: 'EPSG:25833' }, origin)).toBeUndefined();
        expect(sourceToScene(undefined, origin)).toBeUndefined();
    });

    test('an aligned facade fills its cut-out along the scene axes', () => {
        const box = cutoutInScene(cutout, origin);
        expect(box.rotationY).toBeCloseTo(0, 10);
        expect(box.half).toEqual({ x: cutout.width / 2, y: (cutout.top - cutout.bottom) / 2, z: cutout.depth / 2 });
        expect(box.centre.x - box.half.x).toBeCloseTo(-0.446, 2);
        expect(box.centre.x + box.half.x).toBeCloseTo(37.293, 2);
    });

    test('moving the scene on the map takes the cut-out along', () => {
        const next = { ...origin, originE: 2700, originN: 339000, originH: 20, rotation: 12.5 };
        const moved = cutoutInScene(moveCutout(cutout, origin, next), next), still = cutoutInScene(cutout, origin);
        for (const key of ['x', 'y', 'z'] as const) expect(moved.centre[key]).toBeCloseTo(still.centre[key], 7);
        expect(moved.rotationY).toBeCloseTo(still.rotationY, 10);
    });

    test('a facade building is simulated again once the facade is cut out of it', async () => {
        const layer = appstate.addLayerFromBlob(bytes)!;
        await appstate.markFacade(layer, layer.objects[1], true);
        expect(layer.excludedIds()).toEqual(['B002']);
        const own = { ...cutout, objects: ['B002'] };
        expect(describeWithCutout(layer, own)).toMatchObject({ excluded: [], facade: ['B002'], cutout: own });
        const cut = appstate.addLayerFromBlob(bytes, describeWithCutout(layer, own))!;
        expect(cut.excludedIds()).toEqual([]);
        expect(describeWithCutout(cut, undefined).excluded).toEqual(['B002']);
        const [entry] = (appstate as any).requestBody().Environment;
        expect(entry).toMatchObject({ Cutout: own, Excluded: [], FacadeBuildings: ['B002'] });
    });

    test('moving the scene quickly cuts the box once more, at its last place', async () => {
        const descriptor = { ...describeWithCutout(appstate.addLayerFromBlob(bytes)!, { ...cutout, objects: ['B002'] }), hash: decode().hash, facade: ['B002'] };
        const cuts: string[] = [];
        (global as any).fetch = jest.fn().mockImplementation(async (url: string) => {
            const cut = new URLSearchParams(String(url).split('?')[1]).get('cutout');
            if (cut && !String(url).includes('/report')) cuts.push(cut);
            return { ok: true, status: 200, json: async () => ({}), arrayBuffer: async () => bytes.slice().buffer };
        });
        await appstate.restoreEnvironment(origin, [descriptor]);
        cuts.length = 0;
        const last = { ...origin, originE: 2703, rotation: 61 };
        for (const originE of [2701, 2702, 2703]) appstate.setGeoReference({ ...origin, originE });
        appstate.setGeoReference(last);
        await (appstate as any).cutting;
        const moved = moveCutout({ ...cutout, objects: ['B002'] } as any, origin, last);
        expect(cuts).toHaveLength(1);
        expect(appstate.layers.peek()[0].cutout).toEqual(moved);
        appstate.setGeoReference(origin);
        await (appstate as any).cutting;
        expect(appstate.layers.peek()[0].cutout).toEqual({ ...cutout, objects: ['B002'] });
    });

    test('a mesh without a place keeps its card and stays out of the request', async () => {
        appstate.addLayerFromBlob(bytes);
        const answers: Record<string, any> = {
            '/environment/mesh': { hash: 'mesh1', kind: 'reconstructions', name: 'scan.glb', triangles: 5, drawn: true, frame: null },
            '/environment/mesh1/place': { state: 'rejected', message: 'It fits nowhere.', placement: null },
        };
        const fetchMock = jest.fn().mockImplementation(async (url: string) => {
            const key = Object.keys(answers).find(k => String(url).split('?')[0].endsWith(k));
            return { ok: true, status: 200, json: async () => key ? answers[key] : [], arrayBuffer: async () => bytes.slice().buffer };
        });
        (global as any).fetch = fetchMock;
        const frame = Object.assign(new File(['{}'], 'frame.json'), { text: async () => '{"crs":"EPSG:31256"}' });
        await appstate.uploadReconstructions([new File(['x'], 'scan.glb'), frame]);
        const mesh = appstate.layers.peek().find(l => l.category === ObstacleCategory.Reconstruction)!;
        expect(mesh.isUnplaced).toBe(true);
        expect(mesh.isMissing).toBe(false);
        expect(appstate.environmentStatus.peek()).toContain('It fits nowhere.');
        expect((appstate as any).requestBody().Environment.map((e: any) => e.Kind)).toEqual(['buildings']);
        const place = fetchMock.mock.calls.find(c => String(c[0]).includes('/place'))!;
        expect(JSON.parse(place[1].body)).toMatchObject({ Frame: '{"crs":"EPSG:31256"}', Buildings: [appstate.layers.peek()[0].hash] });

        await appstate.restoreEnvironment(undefined, [describeLayer(mesh)]);
        expect(appstate.layers.peek()[0]).toMatchObject({ isUnplaced: true, alignment: { state: 'rejected' } });
    });

    test('a stored request gives back its placement and cut-out', async () => {
        const fetchMock = jest.fn().mockResolvedValue({ ok: false, status: 404 });
        (global as any).fetch = fetchMock;
        const pascal = (o: any) => Object.fromEntries(Object.entries(o).map(([k, v]) => [k[0].toUpperCase() + k.slice(1), v]));
        await appstate.restoreEnvironment(undefined, [{ Hash: 'feed', Kind: 'reconstructions', Name: 'scan.glb', Simulate: false, Placement: pascal(placement), Cutout: pascal(cutout) }]);
        const url = String(layerCalls(fetchMock)[0][0]);
        expect(url).toContain('kind=reconstructions');
        expect(JSON.parse(new URLSearchParams(url.split('?')[1]).get('placement')!)).toEqual(placement);
        const [layer] = appstate.layers.peek();
        expect(layer.isMissing).toBe(true);
        expect(describeLayer(layer)).toMatchObject({ placement, cutout, simulate: false });
    });
});

describe('reading a facade model', () => {
    test('units, axes and size apply to every point of the file', () => {
        expect(fromFile({ x: 1, y: 2, z: 3 }, DEFAULT_FRAME)).toEqual({ x: 1, y: 3, z: -2 });
        const cm = fromFile({ x: 100, y: 200, z: 300 }, readFrame({ Unit: 0.01, Up: 'Y', Fit: 1.02 }));
        expect(cm.x).toBeCloseTo(1.02, 12);
        expect(cm.y).toBeCloseTo(2.04, 12);
        expect(cm.z).toBeCloseTo(3.06, 12);
        expect(readFrame(null)).toEqual(DEFAULT_FRAME);
    });

    test('a seed keeps its place in the tray and its depth when the model changes size', () => {
        const seed = new Seed('sp', 0.5, 0.29, 0.2, 0, false);
        seed.follow(DEFAULT_FRAME, { unit: 1, up: 'Z', fit: 1.1 });
        expect(seed.px.peek()).toBeCloseTo(0.55, 12);
        expect(seed.pz.peek()).toBeCloseTo(0.22, 12);
        expect(seed.py.peek()).toBeCloseTo(0.3 * 1.1 - 0.01, 12);
        seed.follow({ unit: 1, up: 'Z', fit: 1.1 }, DEFAULT_FRAME);
        expect(seed.py.peek()).toBeCloseTo(0.29, 12);
    });
});
