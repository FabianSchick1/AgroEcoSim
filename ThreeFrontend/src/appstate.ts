import { saveRunArchive, readRunArchive, localArchiveFrame } from "./helpers/RunArchive";
import { Signal, batch, computed, effect, signal } from "@preact/signals";
import { BackendURI } from "./config";
import BinaryReader from "./helpers/BinaryReader";
import { PlantModel } from "./helpers/Scene";
import * as SignalR from "@microsoft/signalr";
import { Seed } from "./helpers/Seed";
import { Obstacle } from "./helpers/Obstacle";
import { BaseRequestObject } from "./helpers/BaseRequestObject";
import { VisualMappingOptions } from "./render/core/PlantColors";
import { activeRenderer } from "./render/IViewportRenderer";
import { vec2, addScaled2 } from "./render/core/Vec3";
import { downloadBinary, downloadBlob, downloadText, timestampedName } from "./helpers/download";
import {
    buildObstacleLightExport, IObstacleLight, IObstacleLightMeta, IObstacleLightSelection,
    obstacleValueOn, ObstacleMappingOptions, obstacleMappingSpec, stepDate,
} from "./helpers/ObstacleLight";
import { canDeflate, deflateBytes, inflateBytes } from "./helpers/deflate";
import { ALTITUDE, AZIMUTH, AZIMUTH_OFFSETS, DEFAULT_INITIAL_DATE, LATITUDE, LONGITUDE, SolarSite } from "./helpers/Sun";
import { LIGHTING_OFF, LightingOptions, SHADOW_NORMAL_OFFSET_TEXELS, lightingFromLegacyTier } from "./render/core/Lighting";
import { Species } from "./helpers/Species";
import { IObjImport, Parse } from "./helpers/ObjParser";
import { BoxTerrainItem, ITerrainItem, MeshTerrainItem } from "./helpers/Terrain";
import { IStoredRun, camelizeTopLevel } from "./helpers/StoredRun";
import { ObstacleCategory } from "./helpers/ObstacleCategory";
import {
    EnvironmentLayer, EnvironmentLayerDescriptor, EnvironmentObject, GeoReference,
    LayerAlignment, LayerCutout, LayerPlacement,
    applyDescriptor, categoryKinds, categoryOfKind, describeLayer, describeWithCutout, moveCutout, readCutout, readPlacement,
} from "./helpers/EnvironmentLayer";
import { DEFAULT_FRAME, FieldModelFrame, FieldModelReading, MAX_FIT, MIN_FIT, fromFile, readFrame } from "./helpers/FieldModel";
import { LayerOrigin, activeOrigin, isShared, loadedOrigins, originOf, readOrigin, samePlace, sharedCategories } from "./helpers/LayerSources";
import { Scans } from "./helpers/Scans";
import type { ReconstructionReport } from "./helpers/Scans";
import { groupBounds, rotateY } from "./render/core/GroupPicker";
import { FacadeAlignment, FacadeReference, facadeShape, readSiteReference } from "./helpers/FacadeAlignment";
import { CAMERA_FAR } from "./render/core/Mat4";

interface RetryContext {
    readonly previousRetryCount: number; //The number of consecutive failed tries so far.
    readonly elapsedMilliseconds: number; // The amount of time in milliseconds spent retrying so far.
    readonly retryReason: Error; // The error that forced the upcoming retry.
}

const InfiniteHubRetry = {
    nextRetryDelayInMilliseconds(retryContext: RetryContext): number | null {
        switch (retryContext.previousRetryCount)
        {
            case 0: case 1: return 200;
            case 2: case 3: return 500;
            case 4: case 5: case 6: case 7: return 1000;
            case 8: case 9: case 10: case 11: return 2000;
            default: return 5000;
        }
    }
}

const hubConnection = new SignalR.HubConnectionBuilder().withUrl(`${location.protocol}//${BackendURI}/SimSocket`).withAutomaticReconnect(InfiniteHubRetry).build();
//"rejected", not "reject". The server method is Rejected() and the SignalR JS client lower-cases
//handler names, so the old registration never matched and a refused run told the user nothing at
//all - the Simulate button simply did nothing.
hubConnection.on("rejected", () => {
    console.warn("A simulation is already running on this connection. Wait for it to finish, or stop it first.");
    st.computing.value = false;
});
hubConnection.on("progress", (step: number, length: number) => {
    batch(() => {
        st.simStep.value = step + 1;
        st.simLength.value = length;
    });
    //The server is usually well ahead of what this tab holds. It exports and stores every step
    //while the wire sends a frame only when the browser asks for one, and at several thousand
    //plants the browser asks rarely - so the slider used to span the handful of frames that had
    //arrived while the counter below it said 550/1080. Same run, two numbers, and the honest one
    //was the small print.
    maybeSyncTimeline(step + 1);
});

/**
 * Keeps the timeline in step with the run WHILE it computes.
 *
 * The index is eight bytes per frame, so catching up on a 1,080-step run costs about 8 KB - and
 * what it buys is a slider that spans everything computed so far, with each payload fetched only
 * if the user actually scrubs onto it. That is the whole "keep `t`, stream `s`" idea applied to a
 * live run rather than only to a finished one.
 *
 * Throttled on both sides: never more than one request in flight, never more often than every
 * couple of seconds, and only when the run is actually ahead of what is held. `Progress` arrives
 * once per simulated step, which at a large stand is far too often to fetch anything.
 */
/**
 * Settles when the startup species fetch has finished, however it finished.
 *
 * Anything that REPLACES the species list has to wait for it. The fetch is fired from the module
 * body and assigns `st.species.value` when it lands, so a stored run applied before then has its
 * species silently overwritten a moment later by the defaults - and the plants are then drawn with
 * the wrong morphology, with nothing having failed. Declared here, and only assigned at the fetch,
 * so awaiting it before that point is a no-op rather than a hazard.
 */
let speciesReady: Promise<unknown> = Promise.resolve();

let timelineSyncing = false;
let lastTimelineSync = 0;
const TIMELINE_SYNC_INTERVAL_MS = 2000;
const TIMELINE_SYNC_LAG_FRAMES = 4;

function maybeSyncTimeline(serverSteps: number) {
    const runId = st.runId.peek();
    if (!runId || timelineSyncing) return;
    if (serverSteps - st.history.length < TIMELINE_SYNC_LAG_FRAMES) return;
    const now = Date.now();
    if (now - lastTimelineSync < TIMELINE_SYNC_INTERVAL_MS) return;
    lastTimelineSync = now;
    timelineSyncing = true;
    //`false`, so a user who has scrubbed back to look at something is not yanked to the newest
    //frame every two seconds.
    void syncTimelineToIndex(runId, false).finally(() => { timelineSyncing = false; });
}

hubConnection.on("result", (result: ISimResponse) => {
    if (result.debug?.length > 0)
        console.log(result.debug);

    const step = result.stepTimes.length - 1;
    if (st.history.length == 0 || st.history[st.history.length - 1].t < step)
    {
        //Convert once and retain the BYTES, not the base64 the wire delivered. The string is
        //4/3 the size for no benefit, and dropping it here lets it be collected immediately
        //instead of being held for the rest of the session.
        const binaryScene = base64ToArrayBuffer(result.scene);
        lastReceivedIndex = upsertHistoryFrame(step, binaryScene);
        const reader = new BinaryReader(binaryScene);
        const scene = reader.readAgroScene();

        //console.log(result.stepTimes);
        batch(() => {
            st.plants.value = result.plants;
            st.scene.value = scene;
            st.computing.value = false;
            st.renderer.value = result.renderer;
            st.simLength.value = 0;
            st.historyCount.value = st.history.length;
            st.obstacleLight.value = result.obstacleLight;
            st.obstacleLightMeta.value = result.obstacleLightMeta;
            st.obstacleLightSelection.value = result.obstacleLightSelection;
        });
    }
    else
    {
        //console.log(result.stepTimes);
        batch(() => {
            st.plants.value = result.plants;
            st.computing.value = false;
            st.renderer.value = result.renderer;
            st.simLength.value = 0;
            st.obstacleLight.value = result.obstacleLight;
            st.obstacleLightMeta.value = result.obstacleLightMeta;
            st.obstacleLightSelection.value = result.obstacleLightSelection;
        });
    }

    //Stop waiting for frames that are not coming.
    //
    //The playback machine cannot do this for itself. It only advances when something wakes it,
    //and the thing that wakes it is a frame arriving - so after the last one it simply stays in
    //ForwardWaiting for the rest of the session, which leaves a finished run reading as "playing"
    //with the step controls disabled over a history that is entirely there.
    if (st.playing.peek() === PlayState.ForwardWaiting)
        batch(() => {
            st.playing.value = PlayState.None;
            st.playPointer.value = Math.max(0, Math.min(st.playPointer.peek(), st.history.length - 1));
        });

    //The run is over and the stored timeline is final, so take it whole.
    //
    //The wire is deliberately lazy - a frame is sent only when the client asks for one - while
    //the server exports and stores EVERY step. So the history built up during a run is whatever
    //the browser managed to keep up with, and a run that stored 1,440 frames may have streamed
    //sixty. The rest were on disk and unreachable from the page that asked for them. Now they
    //are simply frames whose payload has not been fetched yet, like any evicted one.
    const finishedRun = st.runId.peek();
    if (finishedRun) void syncTimelineToIndex(finishedRun, false);
});

//The server stores every frame it computes, so once a run id arrives the client no longer has
//to be the only place the history exists.
hubConnection.on("runStarted", (runId: string) => {
    st.runId.value = runId;
    //There is somewhere to put the frames now, so stop hoarding them here.
    refreshHistoryBudget();
    //Survives a reload. Without it the id is lost, resubscribe() has nothing to rejoin, and the
    //run's stored frames become unreachable from the page that started them.
    try { sessionStorage.setItem('agro.runId', runId); } catch { /* private mode, not fatal */ }
});

/**
 * Where the run is and what weather it will see, sent once just after `runStarted`.
 *
 * Both are run-level facts the viewport needs per TIMESTEP, which is exactly why they arrive
 * this way instead of riding the frame format: the playhead can land on a step whose frame was
 * evicted, and an offline export renders steps it never puts the playhead on at all.
 *
 * The time zone in particular can only come from here. The server derives it from the
 * coordinates and no browser API does the same, so a client that guessed would shift every sun
 * position, every shadow and the whole sky by the offset while still looking plausible.
 */
hubConnection.on("runSite", (site: ISimRunSite) => {
    batch(() => {
        st.latitude.value = site.latitude;
        st.longitude.value = site.longitude;
        st.altitude.value = site.altitude;
        st.azimuthBase.value = site.azimuthBase ?? st.azimuthBase.peek();
        st.azimuthOffset.value = site.azimuthOffset ?? st.azimuthOffset.peek();
        st.siteTimeZone.value = site.timeZone || undefined;
        st.weather.value = decodeSkyCoverage(site.skyCoverage);
    });
});

/**
 * Raw little-endian float32, one per timestep, base64 over the wire as the frames are.
 *
 * Copied into a fresh Float32Array rather than wrapped in place: base64ToArrayBuffer has no
 * alignment guarantee, and a Float32Array view needs its offset to be a multiple of four.
 */
function decodeSkyCoverage(base64: string | undefined): Float32Array | undefined {
    if (!base64) return undefined;
    const bytes = base64ToArrayBuffer(base64);
    const count = Math.floor(bytes.byteLength / 4);
    if (count === 0) return undefined;
    const out = new Float32Array(count);
    new Uint8Array(out.buffer).set(bytes.subarray(0, count * 4));
    return out;
}

hubConnection.on("preview", (result: ISimPreview) => {
    const binaryScene = base64ToArrayBuffer(result.scene);
    //Filed by step, not appended: the timeline may already know about this step from the run
    //index. `historySize` is updated inside, and before eviction runs - otherwise the loop
    //weighs a total that is missing the very frame that pushed it over.
    lastReceivedIndex = upsertHistoryFrame(result.step, binaryScene);
    st.historyCount.value = st.history.length;
    scheduleCompression();

    //Over budget, drop the oldest payloads - the server has them. Only when it does NOT (an old
    //server, or a session with no run behind it) is there nothing to do but stop the run, which
    //at least leaves a saveable session rather than a dead tab.
    //Read the signal, not the function that seeded it: the HUD measures against the signal, so
    //using the raw function here would let the two disagree - and it would ignore any budget the
    //user or a test had set.
    if (st.historySize.peek() > st.historyBudget.peek()) {
        if (st.runId.peek()) evictOldestPayloads();
        else st.stopForMemory();
    }

    if (st.playing.peek() == PlayState.ForwardWaiting)
    {
        st.previewRequestAfterSceneUpdate = true;
        const reader = new BinaryReader(binaryScene);
        const scene = reader.readAgroScene();
        batch(() => {
            st.scene.value = scene;
            st.renderer.value = result.renderer;
        });
    }
    else
    {
        batch(() => {
            st.renderer.value = result.renderer;
            st.previewRequest.value = true;
        });
    }
});

hubConnection.on("terrain", (response: Uint8Array) => {
    const binaryTerrain = base64ToArrayBuffer(response);
    const reader = new BinaryReader(binaryTerrain);
    const result = reader.readTerrain();
    st.terrainList = result.terrains;
    //Only the FACADE is replaced. Filtering on "is a mesh" would also throw away every environment
    //layer - the surrounding buildings are meshes too, and they do not belong to the field model.
    st.obstacles.value = [...st.obstacles.value.filter(x => x.category !== ObstacleCategory.Facade), ...result.obstacles];
    st.bumpTerrain();
})

/**
 * Whether the hub is usable, as a signal.
 *
 * `hubConnection.state` is a plain field, so an effect that consulted it could not be woken
 * when it changed - and a preview request made before the socket came up was simply dropped.
 * Because `previewRequest` was already `true`, setting it `true` again was not a change and
 * did not re-run the effect either, so the request loop stalled for the rest of the session:
 * the simulation ran to completion server-side and the viewport only updated at the very end.
 * Whether that race was lost came down to how fast the browser opened the WebSocket, which is
 * why it appeared in Firefox and not in Chromium.
 */
const hubConnected = signal(false);

const start = async() => {
    try {
        await hubConnection.start();
    } finally {
        hubConnected.value = hubConnection.state === SignalR.HubConnectionState.Connected;
        //Also here, not only in onreconnected. `onclose` falls back to start(), which opens a
        //brand-new connection with a new id - so without this a hard drop would leave the run
        //ticking server-side with this tab silently detached from its group.
        if (hubConnected.value) void resubscribe();
    }
};
hubConnection.onclose(() => { hubConnected.value = false; start(); });
hubConnection.onreconnecting(() => { hubConnected.value = false; });
hubConnection.onreconnected(() => { hubConnected.value = true; resubscribe(); });

/**
 * Rejoins the run after the socket came back.
 *
 * A run no longer belongs to a connection - it belongs to the runner, and its frames go to a
 * SignalR group named by the run id. A reconnect gets a NEW connection id, so without rejoining
 * that group the run would carry on server-side while this tab heard nothing more from it.
 */
async function resubscribe() {
    if (!st.runId.peek()) {
        try {
            const saved = sessionStorage.getItem('agro.runId');
            if (saved) st.runId.value = saved;
        } catch { /* private mode */ }
    }
    const runId = st.runId.peek();
    if (!runId) return;

    //Rebuild the timeline BEFORE rejoining. Frames arriving from here on are appended, so an
    //empty history would start the run again at whatever step the reload happened to land on and
    //everything computed before it would be unreachable from the page that asked for it.
    const restored = st.history.length === 0 ? await syncTimelineToIndex(runId, true) : 0;

    try {
        const ok = await hubConnection.invoke('subscribe', runId);
        if (!ok) {
            //Finished, evicted, or from a previous server process. Its frames may still be
            //readable - which is exactly what `restored` just established - but nothing further
            //will arrive on the socket.
            const held = st.history.length;
            console.warn(held > 0
                ? `Run ${runId} is no longer computing; its ${held} stored frames remain readable.`
                : `Run ${runId} is gone from the server.`);
            //Only when there is genuinely nothing left. `restored` is zero on the second pass
            //through here too - recoverRun() hydrates first and then opens the socket, which
            //re-enters this function with a history it has already rebuilt.
            if (held === 0) forgetRun();
        }
    } catch (err) {
        console.warn('Could not rejoin the run after reconnecting:', err);
    }
}

/**
 * Drops this tab's association with a server-side run.
 *
 * Worth doing explicitly rather than leaving a dead id in place. Eviction is only safe because
 * the server is assumed to hold what it drops, so an id that no longer resolves turns "the server
 * has it" into silent data loss - and a re-fetch against a run that has been replaced returns the
 * same step of a different simulation, which decodes perfectly and is simply the wrong plants.
 */
function forgetRun() {
    st.runId.value = '';
    //Nothing behind the client any more: a dropped frame would be gone, so go back to holding on.
    refreshHistoryBudget();
    try { sessionStorage.removeItem('agro.runId'); } catch { /* private mode */ }
}

/**
 * Reattaches to the run this tab started, after a reload.
 *
 * Nothing did this before, and the socket is not opened on page load either, so a reload during a
 * long run left the simulation computing server-side with no one listening until the unwatched
 * grace period stopped it - while the tab showed an empty timeline and no hint that a run existed.
 * The frames were on disk the whole time.
 *
 * Deliberately quiet: no run id, no server, or a run the server has forgotten all end with the
 * page in exactly the state it would have been in anyway.
 */
async function recoverRun(): Promise<boolean> {
    let saved = '';
    try { saved = sessionStorage.getItem('agro.runId') ?? ''; } catch { return false; }
    if (!saved) return false;

    const meta = await fetchStoredRun(saved);
    if (!meta) { forgetRun(); return false; }

    st.runId.value = saved;
    refreshHistoryBudget();
    //The clock multiplies a frame's step by this, so without it a recovered run is drawn on the
    //wrong timeline - and it is not otherwise recoverable from the page.
    st.simHoursPerTick = meta.hoursPerTick;
    //The soil, which a reload loses with everything else in the tab: it arrives over the socket at
    //upload time and is never part of a frame. Without it a recovered run - one still computing
    //just as much as a finished one - draws its plants floating in an empty field, which reads as
    //a broken scene rather than as a reload. The store keeps it for exactly this.
    await st.restoreStoredTerrain(saved, meta.hasTerrain, meta.fieldModelName);
    st.adoptStoredModel(meta);
    //And the scenario behind it. A reload empties the editor, so without this the run comes back
    //as frames over the right trays with somebody else's species, seeds and length beside them -
    //and Fork from that state would carry the defaults rather than the run.
    try { await st.restoreStoredScenario(saved); }
    catch (err) { console.warn(`Could not restore the scenario of run ${saved}:`, err); }
    if (await syncTimelineToIndex(saved, true) === 0) { forgetRun(); return true; }

    //A finished run needs no socket at all: its timeline is final and its frames come over REST.
    //That is the common case - reloading to look at a run that has ended - and it should not
    //open a websocket to do nothing.
    if (meta.status !== 'running') return true;

    //Still computing, so put the tab back into the state it was in before the reload.
    //
    //Rejoining the group is NOT enough to resume streaming. The wire is deliberately lazy: the
    //server sends a frame only while the client is asking for one, and a freshly loaded page is
    //asking for nothing. Without this the reattached tab sits on a timeline frozen at the moment
    //of the reload while the run computes on, which looks exactly like a failed reattach.
    if (hubConnection.state !== SignalR.HubConnectionState.Connected) await start();
    batch(() => {
        st.computing.value = true;
        st.simLength.value = meta.totalSteps;
        //The step reached, not the number of files. They are the same only at a stride of one,
        //and with a stride the counter would read a quarter of the true progress.
        st.simStep.value = meta.lastStep;
        st.playing.value = PlayState.ForwardWaiting;
    });
    st.previewRequest.value = true;
    return true;
}

const WORKSPACE_KEY = 'agro.workspace';

/**
 * Brings back what was loaded before the page was reloaded: the layers, the facade, the site.
 *
 * Only names and switches are kept in the browser. The files are on the server, under the hash of
 * their content, so nothing is dropped or uploaded a second time.
 */
async function restoreWorkspace() {
    let saved: any;
    try { saved = JSON.parse(localStorage.getItem(WORKSPACE_KEY) ?? 'null'); } catch { return; }
    if (!saved) return;
    batch(() => {
        for (const [category, s] of Object.entries(saved.categories ?? {}) as [string, any][]) {
            const target = st.categorySwitches[Number(category) as ObstacleCategory];
            if (!target) continue;
            target.visible.value = s?.visible ?? true;
            target.simulate.value = s?.simulate ?? target.simulate.peek();
        }
        const site = saved.site;
        if (site) {
            st.latitude.value = site.latitude ?? st.latitude.peek();
            st.longitude.value = site.longitude ?? st.longitude.peek();
            st.altitude.value = site.altitude ?? st.altitude.peek();
            st.azimuthBase.value = site.azimuthBase ?? st.azimuthBase.peek();
            st.azimuthOffset.value = site.azimuthOffset ?? st.azimuthOffset.peek();
        }
        st.facadeReference.value = saved.reference ?? {};
        st.showGuessed.value = saved.showGuessed ?? false;
    });
    await st.restoreEnvironment(saved.geoReference, saved.layers, undefined, saved.sources);

    const facade = saved.facade;
    //Without its model there is nothing to cut out of the building.
    if (!facade?.hash) { await st.forgetAlignment(); return; }
    batch(() => {
        st.fieldItemRegex.value = facade.regex ?? st.fieldItemRegex.peek();
        st.fieldItemRegexMaterial.value = facade.regexMaterial ?? st.fieldItemRegexMaterial.peek();
        st.fieldResolution.value = facade.resolution ?? st.fieldResolution.peek();
    });
    let problem: string | undefined;
    try { problem = await st.openFieldModel(facade.hash, facade.name ?? '', readFrame(facade.frame)); }
    catch (err) { console.warn('The facade model was not restored:', err); problem = `${facade.name} could not be loaded.`; }
    batch(() => {
        st.fieldModelMessage.value = problem ?? '';
        if (!problem) return;
        //Still the facade of this scene: the next reload or run asks the server for it again.
        st.fieldModelHash.value = facade.hash;
        st.fieldModelPath.value = facade.name ?? '';
        st.fieldModelFrame.value = readFrame(facade.frame);
    });
    if (saved.alignment) st.facadeAlignment.value = FacadeAlignment.from(saved.alignment);
}

/** Keeps `restoreWorkspace`'s memory up to date from here on. */
function rememberWorkspace() {
    effect(() => {
        try { store(); }
        //An effect that throws would break the click that woke it.
        catch (err) { console.warn('The scene is not remembered:', err); }
    });

    function store() {
        //Every read below ends up in the text, so none of them can be optimised away with its subscription.
        const layers = st.layers.value.map(layer => ({ ...describeLayer(layer), revision: layer.revision.value }));
        const hash = st.fieldModelHash.value;
        const text = JSON.stringify({
            geoReference: st.geoReference.value,
            categories: Object.fromEntries(Object.entries(st.categorySwitches)
                .map(([category, s]) => [category, { visible: s.visible.value, simulate: s.simulate.value }])),
            sources: Object.fromEntries(Object.entries(st.layerSources)
                .map(([category, s]) => [category, { chosen: s.chosen.value, both: s.both.value }])),
            showGuessed: st.showGuessed.value,
            site: {
                latitude: st.latitude.value, longitude: st.longitude.value, altitude: st.altitude.value,
                azimuthBase: st.azimuthBase.value, azimuthOffset: st.azimuthOffset.value,
            },
            layers,
            facade: hash ? {
                hash, name: st.fieldModelPath.value, frame: st.fieldModelFrame.value,
                regex: st.fieldItemRegex.value, regexMaterial: st.fieldItemRegexMaterial.value, resolution: st.fieldResolution.value,
            } : undefined,
            reference: st.facadeReference.value,
            alignment: st.facadeAlignment.value,
        });
        try {
            if (layers.length > 0 || hash) localStorage.setItem(WORKSPACE_KEY, text);
            else localStorage.removeItem(WORKSPACE_KEY);
        } catch { /* private mode, or full */ }
    }
}

async function resumeWork() {
    try { if (!await recoverRun()) await restoreWorkspace(); }
    catch (err) { console.warn('Could not restore the last scene:', err); }
    rememberWorkspace();
    void st.refreshDatasets();
    void st.scans.refresh();
}

/**
 * Gives freshly loaded species their leaf and petal outlines back.
 *
 * `Species.load()` copies settings and nothing else: `leafMeshSlices` and `petalMesh` are filled
 * only by the one-shot fetch at startup, against the instances that existed then. So replacing the
 * list - which both opening a stored run and loading a session do - leaves every plant drawing the
 * `Geom.Plane` fallback quad for every leaf and every petal, silently and with nothing in the UI
 * to say why.
 *
 * Copied from the previous same-named instance where there is one, because that costs nothing and
 * covers the common case: a stored run almost always uses the species the page already has. Only a
 * name the page has never seen goes to the network, and a failure there leaves exactly the fallback
 * that would have happened anyway.
 */
function adoptSpeciesGeometry(loaded: Species[], previous: Species[]): Species[] {
    const known = new Map(previous.map(s => [s.name.peek(), s]));
    const missing: Species[] = [];
    for (const species of loaded) {
        const old = known.get(species.name.peek());
        if (old && (old.leafMeshSlices.length > 0 || old.petalMesh)) {
            species.leafMesh = old.leafMesh;
            species.leafMeshSlices = old.leafMeshSlices;
            species.petalMesh = old.petalMesh;
        }
        else missing.push(species);
    }
    if (missing.length > 0) void fetchSpeciesGeometry(missing);
    return loaded;
}

/**
 * Fetches the leaf slices and petal outline for species the page has no geometry for.
 *
 * The slice set rather than the single whole-leaf mesh: a long blade is a chain of leaf organs and
 * each needs its own piece of the outline, or the blade pinches to a point at every joint.
 */
async function fetchSpeciesGeometry(species: Species[]): Promise<void> {
    await Promise.all(species.flatMap(s => [
        fetch(`${location.protocol}//${BackendURI}/Simulation/mesh/leaf/${s.name}/slices`)
            .then(r => r.ok ? r.arrayBuffer() : undefined).then(b => b && s.loadLeafSlices(b))
            .catch(() => { /* the fallback quad is what happens anyway */ }),
        fetch(`${location.protocol}//${BackendURI}/Simulation/mesh/petal/${s.name}`)
            .then(r => r.ok ? r.arrayBuffer() : undefined).then(b => b && s.loadPetalGeometry(b))
            .catch(() => { /* ditto */ }),
    ]));
    //The species objects are mutated in place, so nothing re-runs on its own.
    st.needsRender.value = true;
}

/**
 * How many stored runs one listing asks for. The server clamps to 500.
 *
 * A page, not the store: the panel says so when it comes back full, because the total it prints is
 * the number a user weighs before deleting anything and "200 runs, 31 GB" for a store holding 350
 * and 48 GB sends them looking for a leak that does not exist.
 */
export const RUNS_PAGE_LIMIT = 500;

/** One stored run in full, or undefined when the server has never heard of it. */
async function fetchStoredRun(runId: string): Promise<IStoredRun | undefined> {
    try {
        const res = await fetch(`${location.protocol}//${BackendURI}/simulation/run/${runId}`);
        return res.ok ? await res.json() : undefined;
    } catch { return undefined; }
}

interface IPlantResponse
{
    V: number
}

interface ISimResponse
{
    plants: IPlantResponse[],
    scene: Uint8Array,
    renderer: string,
    debug: string,
    stepTimes: Uint32Array,
    ticksPerMillisecond: number,
    //Only present when the request selected obstacles and the internal light model ran.
    obstacleLight?: IObstacleLight[],
    obstacleLightMeta?: IObstacleLightMeta,
    obstacleLightSelection?: IObstacleLightSelection,
}

interface ISimPreview
{
    scene: Uint8Array,
    renderer: string,
    step: number,
}

/** Mirrors AgroServer/Models/RunSiteResponse.cs. */
interface ISimRunSite
{
    latitude: number,
    longitude: number,
    altitude: number,
    azimuthBase: number,
    azimuthOffset: number,
    timeZone: string, // IANA id of the zone the simulated clock runs on.
    skyCoverage: string, // Cloud cover per timestep, raw little-endian float32, base64 over the wire.
}

interface ITrayModel
{
    panel: number;
    tray: number;
    section: number;
    row: number;
    trayId: string;
    sectionId: string;
    plants: IPlantModel[];
}

export interface IPlantModel
{
    species?: string;
    key?: string;
    type?: string;
    note?: string;
    status?: number;
    x: number;
    y: number;
    z: number;

    speciesName?: string;
    botanicalName? : string;
}

function base64ToArrayBuffer(base64: any) {
    const binaryString = atob(base64);
    const bytes = new Uint8Array(binaryString.length);
    for (let i = 0; i < binaryString.length; i++) {
        bytes[i] = binaryString.charCodeAt(i);
    }
    return bytes;
}

export function arrayBufferToBase64(bytes: Uint8Array): string {
    //Chunked because String.fromCharCode.apply throws RangeError past the argument limit, and
    //a per-byte string concatenation of a 60 MB frame is minutes of work.
    const CHUNK = 8192;
    let s = '';
    for (let i = 0; i < bytes.length; i += CHUNK)
        s += String.fromCharCode.apply(null, bytes.subarray(i, i + CHUNK) as unknown as number[]);
    return btoa(s);
}

/**
 * What one history entry actually costs the heap.
 *
 * The old accounting was `byteLength + 24` while what was retained was the base64 STRING, so the
 * figure in the HUD under-reported reality by 33% - a user watching it pass 1500 Mb was holding
 * about 2.0 GB. Now that the bytes themselves are retained, `byteLength` is the truth; the
 * constant covers the Uint8Array's own object plus its ArrayBuffer, the {t,s} record, and the
 * array slot. V8 charges roughly 96 bytes for a typed array pair even when it wraps nothing.
 */
const HISTORY_ENTRY_OVERHEAD = 136;

function historyEntryBytes(scene: Uint8Array): number {
    return scene.byteLength + HISTORY_ENTRY_OVERHEAD;
}

/**
 * The index of the newest frame actually RECEIVED on the wire, or -1.
 *
 * Not the same as the end of the history any more. The timeline is synced from the run index
 * while the run computes, so it holds entries for steps the server has stored but has not sent -
 * frames with no payload, ahead of the playhead. The transport behaves like a video player
 * buffering: the slider spans what exists, the playhead sits on what has arrived.
 */
let lastReceivedIndex = -1;

/**
 * Files one received frame into the history, by step.
 *
 * A plain `push` was right while the history only ever held frames that had arrived. It stopped
 * being right the moment the timeline started being filled in from the run index during a run: a
 * preview for step 57 would then append a SECOND entry for a step already present, leaving the
 * history non-monotonic with a duplicate `t`. That breaks more than it looks - `isMonotonic` in
 * FrameSource gives up and the whole animation silently falls back to uniform timing, and the
 * slider grows a step that is not a step.
 *
 * Returns where the frame ended up.
 */
export function upsertHistoryFrame(t: number, scene: Uint8Array): number {
    //Sorted by `t`, so a binary search finds the slot whether the frame is new, already known as
    //an index entry, or - after a reconnect - one that arrives twice.
    let lo = 0, hi = st.history.length - 1, at = -1;
    while (lo <= hi) {
        const mid = (lo + hi) >> 1;
        const e = st.history[mid];
        if (e.t === t) { at = mid; break; }
        if (e.t < t) lo = mid + 1; else hi = mid - 1;
    }

    if (at >= 0) {
        const e = st.history[at];
        // A resumed checkpoint can replace this address. The arriving frame owns the slot.
        st.historySize.value += historyEntryBytes(scene) - (e.s ? historyEntryBytes(e.s) : 0);
        st.history[at] = { t, s: scene, plain: true };
        dropCachedScene(at);
        return at;
    }

    const entry = { t, s: scene, plain: true };
    //`lo` is the sorted insertion point, and for a live run it is the end - which is the case
    //worth keeping cheap.
    if (lo >= st.history.length) st.history.push(entry);
    else { st.history.splice(lo, 0, entry); clearSceneCache(); }
    st.historySize.value += historyEntryBytes(scene);
    return lo;
}

/**
 * Frames kept either side of the playhead once eviction starts.
 *
 * Deliberately small and deliberately a COUNT: these are the frames about to be drawn, and
 * re-fetching one mid-playback would stall it. Everything else is the budget's business.
 */
const NEAR_PLAYHEAD = 4;

/**
 * Drops payloads until the history is back inside budget, and stops the run if it cannot get
 * there.
 *
 * The first version kept a fixed window of the newest 64 frames and only considered dropping
 * anything older, which made it a no-op for exactly the runs it exists for. The budget is in
 * BYTES and the window was a COUNT: at the ~108 MB a mature green-facade frame occupies, the
 * budget is crossed around frame 12, so `history.length - 64` clamped to zero and the loop body
 * never executed. Nothing was dropped, nothing was reported, and because a run id was present the
 * `stopForMemory` fallback was skipped too - so the one path that could have saved the tab was
 * disabled by the presence of the thing meant to make dropping safe.
 *
 * Both halves of that are fixed here: the window is byte-driven, and failing to reach the target
 * escalates instead of returning quietly.
 */
export function evictOldestPayloads() {
    const budget = st.historyBudget.peek();
    const target = budget * 0.75;
    const pointer = st.playPointer.peek();
    const last = st.history.length - 1;

    //Two passes, because the comfort window is a luxury and the budget is not.
    //
    //The first pass spares the newest frame and the frames either side of the playhead: those are
    //about to be drawn, and re-fetching one mid-playback stalls it. That is worth a few hundred
    //megabytes when there are a few hundred megabytes to spare.
    //
    //When there are not, the second pass takes them too. It used to stop the run instead, on the
    //reasoning that a handful of frames exceeding the budget leaves nothing to do - but that was
    //written for a client that was the only copy. With a store every one of those frames is on the
    //server and comes back in about three milliseconds, so refusing to drop them buys a smoother
    //scrub at the price of the rest of the simulation. Measured on a mature stand, ten retained
    //frames are hundreds of megabytes against a budget under two gigabytes: the run stopped at
    //simulated month 4 of 10 with 16 GB safely on disk and nothing wrong except this rule.
    const evict = (spareWindow: boolean) => {
        let dropped = 0;
        for (let i = 0; i <= last && st.historySize.peek() > target; ++i) {
            if (spareWindow && (i === last || Math.abs(i - pointer) <= NEAR_PLAYHEAD)) continue;
            //The frame on screen is the one exception that survives both passes: dropping it would
            //blank the viewport until a round trip completed, and it is a single frame.
            if (!spareWindow && i === pointer) continue;

            const e = st.history[i];
            if (!e || !e.s) continue;
            st.historySize.value -= historyEntryBytes(e.s);
            e.s = undefined;
            ++dropped;
        }
        return dropped;
    };

    let dropped = evict(true);
    //Only when a store can serve them back. Without one a dropped frame is gone, and the old
    //behaviour - stop the run, keep what was computed - remains the right trade.
    const recoverable = !!st.runId.peek();
    if (st.historySize.peek() > budget && recoverable) dropped += evict(false);

    if (dropped > 0) st.evictedFrames.value += dropped;

    //Still over after dropping everything droppable. With a store that means ONE frame - the one
    //being displayed - exceeds the whole budget, and no amount of eviction will help; without one
    //it means the frames worth keeping do. Either way the tab cannot hold what is arriving.
    if (st.historySize.peek() > budget) st.stopForMemory();
}

/**
 * Hands every resident frame payload back to the server, which already has them.
 *
 * Eviction does this under pressure, one budget's worth at a time. This does it deliberately, and
 * it exists because of the arithmetic at production scale: one 7,700-plant frame on screen costs
 * about 1.1 GB of heap all by itself, so a tab that has just finished a long run is already near
 * its ceiling before an export allocates anything. The frames are on disk; the export reads them
 * one at a time; holding the whole run in memory as well buys nothing and is what puts the tab
 * over the edge.
 *
 * Does nothing without a run id. Then the payloads really are the only copy.
 *
 * Returns how many were released.
 */
export function releaseHeldFrames(keepAround = -1): number {
    if (!st.runId.peek()) return 0;
    let dropped = 0;
    for (let i = 0; i < st.history.length; ++i) {
        //A small window is kept around a frame the caller says it is about to need, so releasing
        //does not immediately cost a round trip for the frame on screen.
        if (keepAround >= 0 && Math.abs(i - keepAround) <= NEAR_PLAYHEAD) continue;
        const e = st.history[i];
        if (!e || !e.s) continue;
        st.historySize.value -= historyEntryBytes(e.s);
        e.s = undefined;
        ++dropped;
    }
    if (dropped > 0) st.evictedFrames.value += dropped;
    return dropped;
}

/**
 * Rehydrates a saved session's history.
 *
 * The on-disk format keeps base64, so sessions saved before the in-memory switch to bytes still
 * load. Entries are converted in place and the strings dropped as we go, so loading a large
 * session does not hold both representations at once.
 */
export function decodeSavedHistory(saved: unknown): { t: number, s: Uint8Array | undefined, plain: boolean }[] {
    if (!Array.isArray(saved)) return [];
    const out: { t: number, s: Uint8Array | undefined, plain: boolean }[] = new Array(saved.length);
    for (let i = 0; i < saved.length; ++i) {
        const e = saved[i];
        out[i] = { t: e.t, s: typeof e.s === 'string' ? base64ToArrayBuffer(e.s) : e.s, plain: true };
        saved[i] = undefined;
    }
    return out;
}

/**
 * What a history actually occupies, counted from the entries themselves.
 *
 * Legacy JSON holds raw bytes; a binary archive leaves frames on disk until requested.
 * Count the resident payloads rather than trusting a size recorded by a different storage mode.
 */
export function measureHistoryBytes(history: { s: Uint8Array | undefined }[]): number {
    let total = 0;
    for (const e of history)
        if (e && e.s) total += historyEntryBytes(e.s);
    return total;
}

/**
 * How much history to hold before refusing more.
 *
 * Derived from the tab's real ceiling where the browser exposes it. The fraction is deliberately
 * well under 1: the decoded scene, the instance list, the GPU staging buffers and a transient
 * spike of several times the frame size all have to fit in the same heap, and the frame arriving
 * when the limit is reached is itself the largest one so far.
 */
const HISTORY_BUDGET_FRACTION = 0.45;

/**
 * The same budget once the frames also exist on the server.
 *
 * 0.45 was chosen for a client that was the only place the history existed: dropping a frame lost
 * it, so the only alternative to holding on was stopping the run, and holding on was worth
 * pushing. With a run store neither is true - a dropped frame comes back in about three
 * milliseconds - so holding 1.9 GB of recoverable bytes is simply spending the headroom that the
 * rest of the tab needs.
 *
 * And it needs a lot. Measured at 7,700 plants (`tools/visual/heapcheck.mjs`), ONE frame on
 * screen costs 1,148 MB: about 461 MB for the decoded scene, 579 MB in renderer structures that
 * never come back, and only 108 MB - nine per cent - for the payload the budget actually governs.
 * A budget that ignores the other 91 % is not a ceiling, and that is why the tab still died.
 */
const HISTORY_BUDGET_FRACTION_WITH_STORE = 0.15;
const HISTORY_BUDGET_FALLBACK = 1_200_000_000;

function historyBudgetBytes(hasStore: boolean): number {
    const fraction = hasStore ? HISTORY_BUDGET_FRACTION_WITH_STORE : HISTORY_BUDGET_FRACTION;
    const limit = (performance as any)?.memory?.jsHeapSizeLimit;
    return typeof limit === 'number' && limit > 0
        ? limit * fraction
        : HISTORY_BUDGET_FALLBACK * (fraction / HISTORY_BUDGET_FRACTION);
}

/** Re-reads the budget for the current storage situation. */
function refreshHistoryBudget() {
    st.historyBudget.value = historyBudgetBytes(!!st.runId.peek());
}

/** What the server builds a layer from, besides the file itself. */
type LayerSource = { extent?: number[]; ground?: string[]; placement?: LayerPlacement; cutout?: LayerCutout };

/** A file in the server's library. Mirrors `StoredDataset` in AgroServer/Models/DatasetModels.cs. */
export type StoredDataset = {
    hash: string;
    kind: string;
    name: string;
    size: number;
    added: string;
    used: string;
    /** A stored run was built from it. */
    inUse: boolean;
};

/** The connection that was given the facade model on screen; the server keeps one model per connection. */
let fieldModelConnection: string | null = null;

/** Why the server refused something, in its own words where it gave any. */
async function refusal(res: Response, what: string) {
    const reason = (await res.text()).trim();
    if (reason.length > 0) return reason;
    return res.status === 404
        ? `The running simulation server has no ${what}: it is an older build. Rebuild and restart it.`
        : `The server refused the request (HTTP ${res.status}).`;
}

const grounded = (category: ObstacleCategory) =>
    category === ObstacleCategory.Tree || category === ObstacleCategory.Road || category === ObstacleCategory.Surface;

/** Index of `Backward` in AZIMUTH_OFFSETS: a scene whose -Z is north, with no compensation. */
const AZIMUTH_BACKWARD = AZIMUTH_OFFSETS.findIndex(x => x.label === 'Backward');

const round2 = (value: number) => Math.round(value * 100) / 100;

function exportObstacle(o: Obstacle) {
    const base = { T: o.type.peek(), H: o.height.peek(), D: o.thickness.peek(),
                    P: { X: o.px.peek(), Y: o.py.peek(), Z: o.pz.peek() },
                    O: o.angleY.peek() };
    switch (o.type.peek()) {
        case "umbrella": return { ...base, R: o.wallLength_UmbrellaRadius.peek() };
        default: return { ...base, L: o.wallLength_UmbrellaRadius.peek() };
    }
}

export enum PlayState {
    None, //noop
    Backward, //playing backward
    Forward, //playing forward
    ForwardWaiting, //playing forward and waiting for new frames to come
    SeekBackward, //jump to the first frame
    SeekForward, //jump to the last frame
    NextBackward, //one frame backward
    NextForward, //one frame forward
    Seek //jump to the specified frame
}

class State {
    // SETTINGS
    hoursPerTick = signal(4);
    totalHours = signal(1440);
    fieldResolution = signal(0.05);
    fieldSizeX = signal(10);
    fieldSizeZ = signal(10);
    fieldSizeD = signal(4);
    fieldCellsX = computed(() => Math.ceil(this.fieldSizeX.value / this.fieldResolution.value));
    fieldCellsZ = computed(() => Math.ceil(this.fieldSizeZ.value / this.fieldResolution.value));
    fieldCellsD = computed(() => Math.ceil(this.fieldSizeD.value / this.fieldResolution.value));
    terrainList: ITerrainItem[] = [];
    terrainTimestamp = signal(Date.now());
    initNumber = signal(42);
    randomize = signal(false);
    renderMode = signal(3); //3 is Internal CPU

    /**
     * Substring that selects which obstacles get a leaf area index and a solar load, e.g. "Wand"
     * for the walls of an imported building. Empty measures nothing, which is the default because
     * the measurement costs rays on every simulation step.
     *
     * Only the internal CPU light model measures - render mode 3, or 1 and 2 once their renderer
     * fails to answer and they fall back to it.
     */
    leafAreaIndexObstacles = signal("");
    /** Measurement points spread over the selected obstacles, in proportion to area. */
    leafAreaIndexSensors = signal(32768);
    /** How far in front of a surface foliage still counts towards its leaf area index, metres. */
    leafAreaIndexDepth = signal(3);
    /** Height of the bands each obstacle is resolved into, metres. */
    leafAreaIndexBandHeight = signal(0.5);

    //RESPONSE of the leaf area index measurement. Arrives once, with the finished run.
    obstacleLight = signal<IObstacleLight[] | undefined>(undefined);
    obstacleLightMeta = signal<IObstacleLightMeta | undefined>(undefined);
    obstacleLightSelection = signal<IObstacleLightSelection | undefined>(undefined);
    /** Which measured quantity, if any, colours the obstacles in the viewport. */
    obstacleMapping = signal<ObstacleMappingOptions>(ObstacleMappingOptions.None);

    /** Local date the viewport's current step falls on, or undefined before a run has data. */
    shownObstacleDate = computed<string | undefined>(() => {
        const meta = this.obstacleLightMeta.value;
        if (!meta) return undefined;
        //playPointer.value is the subscription and timestepAt turns it into the simulated step;
        //passing the value in rather than calling currentTimestep() is deliberate, see timestepAt.
        return stepDate(meta.initialDate, meta.hoursPerTick, this.timestepAt(this.playPointer.value));
    });

    /**
     * Obstacle name to measured value for the day the viewport is showing, or undefined when
     * nothing is mapped. Recomputed only when the mapping, the data or the shown day changes -
     * the renderer rebuilds vertex colours from it, so it must not churn per frame.
     */
    obstacleMappingValues = computed<Map<string, number> | undefined>(() => {
        const mapping = this.obstacleMapping.value;
        const light = this.obstacleLight.value;
        if (mapping === ObstacleMappingOptions.None || !light || light.length === 0)
            return undefined;

        const date = this.shownObstacleDate.value;
        const values = new Map<string, number>();
        for (const item of light) {
            const value = obstacleValueOn(item, mapping, date);
            if (value !== undefined)
                values.set(item.name, value);
        }
        return values;
    });

    /**
     * Value range the obstacle colours span. Fixed by the mapping where the quantity has a natural
     * scale, so facades stay comparable between runs, and taken from the data only where it does
     * not - avoided irradiation grows with the length of the run.
     */
    obstacleMappingRange = computed<[number, number]>(() => {
        const mapping = this.obstacleMapping.value;
        if (mapping === ObstacleMappingOptions.None)
            return [0, 1];
        const spec = obstacleMappingSpec[mapping];
        if (spec.max !== undefined)
            return [spec.min, spec.max];
        let max = 0;
        const values = this.obstacleMappingValues.value;
        if (values)
            for (const v of values.values())
                max = Math.max(max, v);
        return [spec.min, max > 0 ? max : 1];
    });
    exactPreview = signal(false);
    /**
     * Calendar date the simulation starts on, as YYYY-MM-DD.
     *
     * The frontend never used to send this, so the backend silently fell back to its own
     * default of 2026-02-01 - a very low sun at 48°N, which makes light-driven growth behave
     * quite differently from what a summer start would give. See Agro/AgroWorld.cs.
     */
    initialDate = signal(DEFAULT_INITIAL_DATE);

    /**
     * Where on Earth the world origin sits, and how the scene is turned on the compass.
     *
     * These drive the sun, and through it the shadows, the light the plants receive and the
     * sky. Until now they were compile-time constants on both sides; they are settings, so a
     * run can be sited somewhere other than Vienna.
     */
    latitude = signal(LATITUDE);
    longitude = signal(LONGITUDE);
    /** Metres above sea level. Thins the atmosphere the beam crosses; see SkyDome. */
    altitude = signal(ALTITUDE);
    /**
     * Scene rotation about the up axis before the terrain's own facing is accounted for,
     * degrees. 0 puts the scene's +X (its right vector) due east once the terrain's own
     * compensation is added, and an increasing value turns it clockwise seen from above.
     *
     * It rotates the SUN, not the geometry: it states how the scene's axes are oriented on the
     * compass, and nothing in the scene graph moves.
     */
    azimuthBase = signal(AZIMUTH);
    /**
     * Which way the loaded terrain model faces, as an index into AZIMUTH_OFFSETS. Backward
     * (-Z) is the basic case and needs no compensation; Forward (+Z), the usual case, needs
     * half a turn - see AZIMUTH_OFFSETS for the rest.
     */
    azimuthOffset = signal(0);
    /**
     * The azimuth the sun is actually computed against: azimuthBase plus the compensation for
     * azimuthOffset, wrapped into [0, 360). This is what every renderer reads.
     */
    azimuth = computed(() => {
        const offset = AZIMUTH_OFFSETS[this.azimuthOffset.value] ?? AZIMUTH_OFFSETS[0];
        return ((this.azimuthBase.value + offset.degrees) % 360 + 360) % 360;
    });
    /**
     * The IANA zone the SERVER derived from the coordinates, once it has told us.
     *
     * Undefined until then, and the fallback is the default site's zone. No browser API maps
     * coordinates to a zone, so this cannot be computed here - and guessing is not harmless:
     * the wrong zone shifts every sun position and the whole sky by its offset while still
     * looking completely plausible.
     */
    siteTimeZone = signal<string | undefined>(undefined);

    //SPECIES
    species = signal<Species[]>([Species.Default()]);
    behaviors = signal<string[]>([]);

    //INITIAL SCENE SETUP
    seedsPerField = signal(1);
    seedsOptimalDistance = signal(0.165);
    seeds = signal<Seed[]>([]);
    seedsCount = computed(() => this.seeds.value.length);

    obstacles = signal<Obstacle[]>([]);
    obstaclesCount = computed(() => this.obstacles.value.length);

    //ENVIRONMENT
    /**
     * Where the scene's origin lies in the coordinate system of its imported environment, or
     * undefined for a scene with no georeferenced data.
     *
     * One per scene, set by the first building layer: the buildings are the yardstick every
     * other dataset is placed against. Moving it moves where the FIELD stands in the city - each
     * layer is redrawn at its own offset from it, so nothing is re-uploaded or re-parsed.
     */
    geoReference = signal<GeoReference | undefined>(undefined);
    /** Imported datasets, in the order they were loaded. Their meshes are in `obstacles`. */
    layers = signal<EnvironmentLayer[]>([]);
    /** What the last import did, or why it failed. */
    environmentStatus = signal("");
    environmentBusy = signal(false);
    //Terrain stays out of the simulation by default: on a flat site it shades nothing the sky
    //model does not already account for, and a surface a few centimetres above a field's soil
    //would put every seedling in the dark.
    categorySwitches: Record<ObstacleCategory, { visible: Signal<boolean>; simulate: Signal<boolean> }> = {
        [ObstacleCategory.Generic]: { visible: signal(true), simulate: signal(true) },
        [ObstacleCategory.Building]: { visible: signal(true), simulate: signal(true) },
        [ObstacleCategory.Facade]: { visible: signal(true), simulate: signal(true) },
        [ObstacleCategory.Tree]: { visible: signal(true), simulate: signal(true) },
        [ObstacleCategory.Road]: { visible: signal(true), simulate: signal(false) },
        [ObstacleCategory.Surface]: { visible: signal(true), simulate: signal(false) },
        [ObstacleCategory.Terrain]: { visible: signal(true), simulate: signal(false) },
        //A reconstruction shows the buildings a second time.
        [ObstacleCategory.Reconstruction]: { visible: signal(true), simulate: signal(false) },
    };
    /** For what a scan can supply as well: which source counts while both are loaded, and whether the other one is drawn too. */
    layerSources: Record<number, { chosen: Signal<LayerOrigin>; both: Signal<boolean> }> = Object.fromEntries(
        sharedCategories.map(category => [category, { chosen: signal<LayerOrigin>('scan'), both: signal(false) }]));
    /** Marks what a scan did not show, and was guessed. */
    showGuessed = signal(false);
    scans = new Scans(`${location.protocol}//${BackendURI}/simulation/scans`,
        scan => void this.openReconstruction(scan.result!, scan.name));
    /** The files the server keeps. */
    datasets = signal<StoredDataset[]>([]);
    datasetsStatus = signal("");
    facadeReference = signal<FacadeReference>({});
    facadeAlignment = signal<FacadeAlignment | undefined>(undefined);
    facadeAlignStatus = signal("");
    facadeAlignBusy = signal(false);
    /**
     * Metres to add to a dataset's heights to get metres above sea level, for the site altitude.
     * Vienna's city model measures from Wiener Null, 156.68 m above the Adriatic.
     */
    verticalDatumOffset = signal(156.68);
    /**
     * The far plane the viewport needs. The default clears a facade by an order of magnitude and
     * stops short of a city tile, which is 800 m corner to corner; it only grows once a layer
     * actually reaches that far, so every scene without one keeps the historical depth range.
     */
    cameraFar = computed(() => {
        const origin = this.geoReference.value;
        let reach = 0;
        for (const layer of this.layers.value) {
            if (!layer.obstacle) continue;
            const e = origin?.originE ?? layer.anchorE, n = origin?.originN ?? layer.anchorN;
            const dx = Math.max(Math.abs(layer.envelope[0] - e), Math.abs(layer.envelope[3] - e));
            const dz = Math.max(Math.abs(layer.envelope[1] - n), Math.abs(layer.envelope[4] - n));
            reach = Math.max(reach, Math.hypot(dx, dz));
        }
        //Far enough to stand back and see all of it: the orbit radius is capped at half of this.
        return reach * 6 > CAMERA_FAR ? Math.ceil(reach * 6 / 100) * 100 : CAMERA_FAR;
    });

    //RENDERING
    //The scene graph belongs to whichever renderer is mounted; appstate holds only the data
    //it is built from. See src/render/IViewportRenderer.ts.
    viewportBackend = signal<"auto" | "three" | "webgpu">("auto");
    /**
     * Which HUD tab is showing. Lifted out of app.tsx because the viewport needs it: the
     * transform gizmo is a Three.js control with no WebGPU equivalent, so editing tabs
     * mount the Three backend regardless of preference.
     */
    activeTab = signal("tab-home");

    /**
     * Viewport lighting quality. Purely visual - it never reaches the simulation.
     *
     * Deliberately separate from `renderMode`, which selects the SERVER's light-transport
     * engine and changes the irradiance the plants actually consume.
     */
    //Independent switches rather than a ladder; see LightingOptions. All off is the parity
    //look, which is what keeps the default byte-identical to the WebGL renderer.
    //Physical daylight: a modest sky plus a dominant sun, instead of the historical flat
    //ambient that makes occlusion and indirect light invisible. See LightingOptions.
    lightDaylight = signal(false);
    lightShadows = signal(false);
    lightOcclusion = signal(false);
    lightIndirect = signal(false);
    lightSecondBounce = signal(false);
    //Leaves pass light through to their shaded face. Off by default because, unlike the other
    //switches, the term it adds is live with no sun at all - it modulates the hemisphere
    //ambient, which is the only light the viewport has until something else is ticked.
    lightLeafTranslucency = signal(false);
    //Normal-offset shadow bias in shadow texels. Tunable because the right value depends on
    //the canopy: too little and a leaf shadows itself, too much and light leaks between
    //leaves that genuinely touch.
    shadowBiasTexels = signal(SHADOW_NORMAL_OFFSET_TEXELS);
    /**
     * The physical sky dome as the viewport background, instead of the flat theme colour.
     *
     * Deliberately NOT part of lightingOptions(). It adds no light - it only replaces what is
     * behind the scene - and LightingOptions feeds resolveLighting, whose result shape at the
     * parity setting is an asserted contract. Keeping it out means no churn in that contract
     * and no field resolveLighting has to be told to ignore.
     */
    lightSky = signal(false);
    /**
     * Cloud cover per timestep, 0 = clear .. 1 = fully overcast: the server's
     * Weather[t].SkyCoverage, which is planned in full before step 0 and sent once for the run.
     *
     * Undefined for a run from a server that predates the field, or an archive saved before it.
     * That is a documented fallback to a CLEAR sky, not an error - see skyCoverageAt.
     */
    weather = signal<Float32Array | undefined>(undefined);

    /**
     * The site, peeked. For the non-reactive callers - the mount catch-up and the offline
     * renderer. Anything inside a signal effect must read the signals itself and pass them in,
     * or the effect never re-runs when the site moves.
     */
    solarSite(): SolarSite {
        return {
            latitude: this.latitude.peek(),
            longitude: this.longitude.peek(),
            altitudeM: this.altitude.peek(),
            azimuthDeg: this.azimuth.peek(),
            timeZone: this.siteTimeZone.peek(),
        };
    }

    lightingOptions(): LightingOptions {
        return {
            daylight: this.lightDaylight.peek(),
            shadows: this.lightShadows.peek(),
            occlusion: this.lightOcclusion.peek(),
            indirect: this.lightIndirect.peek(),
            secondBounce: this.lightSecondBounce.peek(),
            leafTranslucency: this.lightLeafTranslucency.peek(),
            shadowBiasTexels: this.shadowBiasTexels.peek(),
        };
    }
    //Diagnostic overlay for the voxel GI's density field. Not persisted and not sent to the
    //server: it shows a rendering intermediate, not anything the simulation knows about.
    showVoxels = signal(false);
    voxelMip = signal(0);
    voxelGain = signal(1);
    voxelAlbedo = signal(false);
    activeBackend = signal<"three" | "webgpu" | undefined>(undefined);

    /**
     * Set while the offline animation renderer is stepping through history.
     *
     * A plain field, NOT a signal: writing it must not trigger any effect, and its only job
     * is to suppress the playback/preview poke that normally follows a plant rebuild.
     */
    offlineRendering = false;

    needsRender = signal(false);
    visualMapping = signal(VisualMappingOptions.Natural);
    plantPick = signal("");
    seedPick = signal(-1);
    terrainPick = signal(-1);

    downloadRoots = signal(false);
    debugBoxes = signal(false);
    showLeaves = signal(true);
    showTerrain = signal(true);
    showRoots = signal(true);
    showObstacles = signal(true);
    showSeeds = signal(true);

    performPicking = signal(true);

    grabbed = computed(() => this.seeds.value.filter((x: Seed) => x.state.value == "grab"));

    //OPERATIONAL STATE
    computing = signal(false);
    playing = signal(PlayState.None);
    playPointer = signal(0);
    playRequest = signal(false);
    previewRequest = signal(false);
    previewRequestAfterSceneUpdate = false;
    simStep = signal(0);
    simLength = signal(0);

    //RESPONSE
    plants = signal<IPlantResponse[]>([]);
    scene = signal<PlantModel[]>([]);
    renderer = signal("");
    samplesPerPixel = signal(2048);
    simHoursPerTick = 1;

    /**
     * The simulation timestep the viewport is currently showing.
     *
     * NOT the same as playPointer: that is an index into `history`, and previews can be
     * skipped, so the two diverge as soon as the backend drops a frame. Using the pointer to
     * drive the clock puts the sun at the wrong time of day - which reads as broken lighting
     * rather than as the units mistake it is.
     */
    currentTimestep(): number {
        return this.timestepAt(this.playPointer.peek());
    }

    /**
     * The simulated timestep a playhead position refers to.
     *
     * Takes the pointer as an argument so a caller inside a signal effect can pass
     * `playPointer.value` and actually subscribe to it. The obvious spelling - reading the
     * signal for its subscription and calling `currentTimestep()` for the value - was written
     * as `(playPointer.value, currentTimestep())`, and terser deletes the discarded operand of
     * a comma expression as dead code. The effect then never re-ran as the animation played,
     * so the sun stayed frozen at whatever time it was when the tier last changed.
     */
    timestepAt(pointer: number): number {
        const i = Math.max(0, Math.min(pointer, this.history.length - 1));
        return this.history[i]?.t ?? 0;
    }

    /**
     * One entry per received timestep.
     *
     * `s` is the V7 scene. It arrives raw and is deflated in the background once it falls out of
     * the hot window, so `plain` says which it currently is - roughly 1.7x on real scene data,
     * which is what float-heavy payloads give.
     */
    history : {t: number, s: Uint8Array | undefined, plain: boolean}[] = [];
    historySize = signal(0);

    /**
     * How many frames the history holds, as a signal.
     *
     * `historySize` used to carry this too: the transport bar asked `historySize.value == 0` to
     * mean "there is nothing to play", and the export panel read it purely to subscribe. That
     * conflation held only while every frame in the history had its payload. It stops being true
     * the moment frames are evicted to the server or a reload rebuilds the timeline from the run
     * index - a history of 600 frames then legitimately occupies zero bytes, and every transport
     * control would be disabled over a run that is entirely intact on disk.
     *
     * Bytes and frames are two different questions. This one answers "how many frames".
     */
    historyCount = signal(0);
    /** Set when a run was stopped because the history filled the heap budget. */
    historyLimitHit = signal(false);
    /** The ceiling `historySize` is measured against, so the HUD can show a share, not a number. */
    historyBudget = signal(historyBudgetBytes(false));
    /**
     * The server-side store backing this run, when there is one.
     *
     * Its presence is what makes dropping a frame from memory safe rather than lossy: with a run
     * id the payload can be fetched back, without one it is gone for good.
     */
    runId = signal('');

    //--- the archive ---------------------------------------------------------------------
    /** Stored runs as the server last reported them. Empty until something asks for them. */
    runs = signal<IStoredRun[]>([]);
    runsLoading = signal(false);
    /** The last thing that went wrong in the runs panel, for the panel to show. */
    runsError = signal('');
    /** A run id while an action on it is in flight, so its row can disable its own buttons. */
    runsBusy = signal('');
    /** The stored run currently open for viewing, as opposed to one this tab is computing. */
    viewingRunId = signal('');
    /**
     * The stored run the NEXT run will be recorded as derived from.
     *
     * Lineage only. Nothing resumes: there is no checkpoint of live world state anywhere in this
     * project, so a continued or forked run is computed again from the recorded request. That
     * reproduces the parent exactly only when the parent was deterministic, which is why the flag
     * is stored per run and shown in the panel.
     */
    lineageParentRunId = signal('');
    /**
     * The stored run whose field model the next run should be built from.
     *
     * Held separately from the lineage because they come apart: a user can fork a run, upload a
     * different facade, and still want the lineage recorded. An upload clears this; nothing else
     * does, so a fork can be re-run repeatedly without the 94 MB model being sent again.
     */
    fieldModelRunId = signal('');

    /**
     * Run sequentially so the result can be reproduced.
     *
     * Off by default because it costs throughput. Measured: with several plants the same request
     * and seed diverges at the FIRST timestep on the parallel path - 59 of 60 frames differed -
     * so a branched scenario could never be compared against the run it came from.
     */
    deterministic = signal(false);
    /**
     * Which contact engine the server runs: 0 the certified engine (growth is certified
     * non-penetrating and suspended otherwise), 1 the soft single-pass engine (contacts bend and
     * fold but never block growth, obstacles included), 2 the mixed engine (soft foliage, hard
     * obstacles and soil), the default. Mirrors `ContactEngineKind` on the server; they are meant
     * to be compared on the same request. See Agro/SOFT_CONTACTS.md. A stored run that predates
     * the field ran under the certified engine, hence the `?? 0` when one is loaded.
     */
    contactEngine = signal(2);
    /** Frames whose payload has been dropped and would have to be re-fetched. */
    evictedFrames = signal(0);

    /**
     * Stops the run because there is no room left to keep its results.
     *
     * Aborting is the point: the frames already received stay valid and saveable, whereas letting
     * the run continue ends in the tab being killed and everything lost. Latched so the abort is
     * sent once, not once per remaining frame.
     */
    stopForMemory() {
        if (this.historyLimitHit.peek()) return;
        this.historyLimitHit.value = true;
        console.warn(
            `Simulation stopped: the stored history reached ` +
            `${(this.historySize.peek() / 1048576).toFixed(0)} MB, the limit this browser tab can hold. ` +
            `The frames computed so far are intact and can be saved or exported.`);
        if (this.computing.peek()) hubConnection.invoke("abort");
    }

    fieldModelPath = signal("");
    /** Names the facade model's source on the server, and how its coordinates are read. */
    fieldModelHash = signal("");
    fieldModelFrame = signal<FieldModelFrame>(DEFAULT_FRAME);
    /** What the server found out about its unit and axes. */
    fieldModelMessage = signal("");
    fieldItemRegex = signal("erde");
    fieldItemRegexMaterial = signal(true);
    fieldModelData?: string = undefined;
    modelParsingProgress = signal(0);
    seedsDistributionData? = "";
    seedsDistributionPath = signal("");

    //METHODS
    private requestBody = () => {
        return {
        HoursPerTick: Math.trunc(this.hoursPerTick.peek()),
        TotalHours: Math.trunc(this.totalHours.peek()),
        FieldResolution: this.fieldResolution.peek(),
        FieldSize: { X: this.fieldSizeX.peek(), D: this.fieldSizeD.peek(), Z: this.fieldSizeZ.peek() },
        Seed: Math.trunc(this.randomize.peek() ? Math.random() * 4294967295 : this.initNumber.peek()),
        InitialDate: this.initialDate.peek(),
        Latitude: this.latitude.peek(),
        Longitude: this.longitude.peek(),
        Altitude: this.altitude.peek(),
        AzimuthBase: this.azimuthBase.peek(),
        AzimuthOffset: this.azimuthOffset.peek(),
        Species: this.species.peek().map(s => s.serialize()),

        Plants: this.seeds.peek().map((p: Seed) => ({ S: p.species.peek(), P: { X: p.px.peek(), Y: p.py.peek(), Z: p.pz.peek() }, F: p.fieldIndex.peek() })),
        //An environment layer's mesh is not one of these: it is named under Environment by the
        //hash of its dataset, and the server builds its obstacles itself.
        Obstacles: this.obstacles.peek().filter((o: Obstacle) => !o.layer).map((o: Obstacle) => exportObstacle(o)),
        GeoReference: this.geoReferenceRequest(),
        Environment: this.environmentRequest(),
        RequestGeometry: true,
        RenderMode: this.renderMode.value,
        SamplesPerPixel: this.samplesPerPixel.value,

        LeafAreaIndexObstacles: this.leafAreaIndexObstacles.value.trim().length > 0 ? this.leafAreaIndexObstacles.value.trim() : null,
        LeafAreaIndexSensors: Math.trunc(this.leafAreaIndexSensors.value),
        LeafAreaIndexDepth: this.leafAreaIndexDepth.value,
        LeafAreaIndexBandHeight: this.leafAreaIndexBandHeight.value,
        ExactPreview: this.exactPreview.value,
        DownloadRoots: this.downloadRoots.value,

        FieldItemRegex: this.fieldItemRegex.value,
        Deterministic: this.deterministic.value,
        ContactEngine: this.contactEngine.value,
        FieldItemRegexMaterial: this.fieldItemRegexMaterial.value,
        FieldModelPath: this.fieldModelPath.value,
        //For running the stored request outside the server; the server knows the frame of the model it was given.
        FieldModelFrame: this.fieldModelHash.value ? { Unit: this.fieldModelFrame.value.unit, Up: this.fieldModelFrame.value.up, Fit: this.fieldModelFrame.value.fit } : undefined,
        //Lineage, and where to get the terrain from when this tab has not uploaded one. Null
        //rather than "" - the server treats an empty string as a run id and looks it up.
        ParentRunId: this.lineageParentRunId.value || null,
        FieldModelRunId: this.fieldModelRunId.value || null,
        //FieldModelData is deliberately NOT sent. `SimulationRequest` has no such member (only
        //`FieldModelKey`, which nothing sets), so System.Text.Json discarded it silently - while
        //every run JSON-stringified, escaped and uploaded the whole facade OBJ again for it.
        //On the 93.7 MB green-facade model that was ~98 MB of upload per run, for nothing. The
        //model reaches the simulation through /simulation/terrain and ClientTerrains instead.
    }};

    private geoReferenceRequest() {
        const g = this.geoReference.peek();
        return g ? { Crs: g.crs, OriginE: g.originE, OriginN: g.originN, OriginH: g.originH, Rotation: g.rotation ?? 0 } : null;
    }

    private environmentRequest() {
        const layers = this.layers.peek().filter(layer => !layer.isMissing && !layer.isUnplaced);
        return layers.length === 0 ? null : layers.map(layer => ({
            Hash: layer.hash,
            Kind: categoryKinds[layer.category] ?? "buildings",
            Name: layer.name,
            Simulate: !layer.isUndrawn && this.isActive(layer) && layer.simulate.peek() && (this.categorySwitches[layer.category]?.simulate.peek() ?? true),
            Extent: layer.extent ?? null,
            Ground: layer.ground ?? null,
            Placement: layer.placement,
            Cutout: layer.cutout,
            Excluded: layer.excludedIds(),
            FacadeBuildings: layer.facadeIds(),
        }));
    }

    //--- environment layers ---------------------------------------------------------------------

    /**
     * Uploads an environment dataset and adds it to the scene.
     *
     * One request: the server parses the file, keeps it under the hash of its bytes and answers
     * with the layer to draw. Nothing is kept per connection, so it works before the socket is
     * up and survives a reconnect.
     */
    uploadEnvironment = async (f: File, kind = "buildings") => {
        if (this.environmentBusy.peek()) return;
        const category = categoryOfKind(kind);
        const extent = category === ObstacleCategory.Building ? undefined : this.buildingExtent();
        if (category !== ObstacleCategory.Building && !extent) {
            this.environmentStatus.value = 'Load the buildings first, from a city model or a scan: trees and terrain are cut to their extent.';
            return;
        }
        const ground = grounded(category) ? this.groundHashes() : undefined;
        const before = this.originUsed(ObstacleCategory.Building);
        this.environmentBusy.value = true;
        this.environmentStatus.value = `Reading ${f.name} ...`;
        try {
            const res = await fetch(
                `${location.protocol}//${BackendURI}/simulation/environment?kind=${encodeURIComponent(kind)}&name=${encodeURIComponent(f.name)}${this.layerQuery({ extent, ground })}`,
                { method: 'post', body: f, headers: { 'Content-Type': 'application/octet-stream' } });
            if (!res.ok) {
                //A 400 carries the reason in plain words: not XML, no buildings, and so on.
                const reason = (await res.text()).trim();
                this.environmentStatus.value = res.status === 404
                    ? 'The running simulation server has no environment import: it is an older build. Rebuild and restart it, then drop the file again.'
                    : reason.length > 0 ? reason : `The server refused the file (HTTP ${res.status}).`;
                return;
            }
            const layer = this.addLayerFromBlob(new Uint8Array(await res.arrayBuffer()), undefined, { extent, ground });
            this.environmentStatus.value = layer
                ? `${layer.name}: ${layer.objects.length} objects, ${layer.triangleCount().toLocaleString()} triangles.`
                : 'The server answered with something that is not a layer.';
            if (layer?.isScan) await this.openReconstruction(layer.hash, layer.name);
            else if (layer) {
                this.fetchReport(layer);
                await this.followUp(layer.hash, category, extent, ground);
                await this.followBuildings(before);
            }
        } catch (err) {
            console.warn('Environment upload failed:', err);
            this.environmentStatus.value = 'The upload failed. Is the simulation server running?';
        } finally {
            this.environmentBusy.value = false;
            void this.refreshDatasets();
        }
    }

    /** What else changes once a layer has arrived: the FMZK's other half, whatever stands on it, meshes it can place. */
    private followUp = async (hash: string, category: ObstacleCategory, extent?: number[], ground?: string[]) => {
        const sibling = category === ObstacleCategory.Road ? ObstacleCategory.Surface : category === ObstacleCategory.Surface ? ObstacleCategory.Road : undefined;
        if (sibling !== undefined) await this.fetchLayer(hash, sibling, { extent, ground });
        if (!grounded(category)) await this.refreshGrounded();
        if (category === ObstacleCategory.Building) await this.refreshPlacements();
    }

    //--- meshes without map coordinates ----------------------------------------------------------

    /**
     * Uploads triangle meshes and places them against the loaded buildings.
     *
     * A frame file (.json, .prj) dropped with a mesh says where the mesh belongs, and is checked. A
     * mesh without one is placed by its shape alone. A frame file on its own goes to the mesh that
     * is already there.
     */
    uploadReconstructions = async (files: File[]) => {
        if (this.environmentBusy.peek()) return;
        const isFrame = (f: File) => /\.(json|prj)$/i.test(f.name);
        const frames = files.filter(isFrame), meshes = files.filter(f => !isFrame(f));
        const loaded = this.layers.peek().filter(l => l.category === ObstacleCategory.Reconstruction && !l.isMissing);
        if (!this.buildingExtent()) {
            this.environmentStatus.value = 'Load the buildings first: reconstructions are placed against them.';
            return;
        }
        if (frames.length > 1 || (frames.length === 1 && (meshes.length || loaded.length) !== 1)) {
            this.environmentStatus.value = 'Drop one mesh with its frame file at a time.';
            return;
        }
        this.environmentBusy.value = true;
        try {
            const frame = frames.length > 0 ? await frames[0].text() : undefined;
            if (meshes.length === 0 && frame !== undefined)
                await this.placeMesh(loaded[0].hash, loaded[0].name, frame);
            for (const mesh of meshes) {
                this.environmentStatus.value = `Reading ${mesh.name} ...`;
                const res = await fetch(`${location.protocol}//${BackendURI}/simulation/environment/mesh?name=${encodeURIComponent(mesh.name)}`,
                    { method: 'post', body: mesh, headers: { 'Content-Type': 'application/octet-stream' } });
                if (!res.ok) { this.environmentStatus.value = await refusal(res, 'mesh import'); continue; }
                const stored = await res.json();
                await this.placeMesh(stored.hash, stored.name, frame);
            }
        } catch (err) {
            console.warn('Mesh upload failed:', err);
            this.environmentStatus.value = 'The upload failed. Is the simulation server running?';
        } finally {
            this.environmentBusy.value = false;
            void this.refreshDatasets();
        }
    }

    /** Has the server place a mesh, and shows the result. A mesh without a place keeps its card, which says why. */
    private placeMesh = async (hash: string, name: string, frame?: string) => {
        this.environmentStatus.value = `Placing ${name} ...`;
        const loaded = this.layers.peek().filter(l => !l.isMissing && this.isActive(l));
        const of = (category: ObstacleCategory) => loaded.filter(l => l.category === category).map(l => l.hash);
        const res = await fetch(`${location.protocol}//${BackendURI}/simulation/environment/${hash}/place`, {
            method: 'post', headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                Buildings: of(ObstacleCategory.Building), Terrain: of(ObstacleCategory.Terrain),
                Extent: this.buildingExtent(), Crs: this.geoReference.peek()?.crs, Frame: frame,
            }),
        });
        if (!res.ok) { this.environmentStatus.value = await refusal(res, 'mesh alignment'); return; }
        const alignment: LayerAlignment = await res.json();
        const category = ObstacleCategory.Reconstruction;
        const previous = this.layers.peek().find(l => l.hash === hash && l.category === category);
        const placement = readPlacement(alignment.placement);
        if (placement) {
            const cutout = this.facadeCutout();
            const descriptor = { ...(previous ? describeLayer(previous) : { simulate: true }), placement, cutout, alignment };
            const layer = await this.fetchLayer(hash, category, { placement, cutout }, descriptor);
            this.environmentStatus.value = layer ? `${name}: ${alignment.message}` : `${name} was placed but could not be loaded.`;
            return;
        }
        this.replaceLayer(previous, EnvironmentLayer.unplaced(hash, name, category, alignment));
        this.environmentStatus.value = `${name} was not placed. ${alignment.message}`;
    }

    /** Places a mesh again, for example after more buildings were loaded. */
    placeAgain = async (layer: EnvironmentLayer) => {
        if (this.environmentBusy.peek()) return;
        this.environmentBusy.value = true;
        try { await this.placeMesh(layer.hash, layer.name); }
        catch (err) {
            console.warn(`Could not place ${layer.name}:`, err);
            this.environmentStatus.value = 'The alignment request failed. Is the simulation server running?';
        }
        finally { this.environmentBusy.value = false; }
    }

    /** New buildings can confirm or place what could not be placed before. */
    private refreshPlacements = async () => {
        for (const layer of this.layers.peek())
            if (layer.category === ObstacleCategory.Reconstruction && (layer.isUnplaced || layer.alignment?.state === 'unchecked'))
                await this.placeMesh(layer.hash, layer.name);
    }

    private replaceLayer(previous: EnvironmentLayer | undefined, next: EnvironmentLayer) {
        batch(() => {
            this.layers.value = [...this.layers.peek().filter(l => l !== previous), next];
            if (previous) this.obstacles.value = this.obstacles.peek().filter(o => o.layer !== previous);
            this.needsRender.value = true;
        });
    }

    //--- the files the server keeps ----------------------------------------------------------------

    refreshDatasets = async () => {
        try {
            const res = await fetch(`${location.protocol}//${BackendURI}/simulation/datasets`);
            if (!res?.ok) return;
            const list = await res.json();
            if (Array.isArray(list)) this.datasets.value = list;
        } catch (err) {
            console.warn('Could not list the stored files:', err);
        }
    }

    /** Takes a file off the list. Runs that were built from it keep it. */
    removeDataset = async (dataset: StoredDataset) => {
        try {
            const res = await fetch(`${location.protocol}//${BackendURI}/simulation/datasets/${dataset.hash}`, { method: 'delete' });
            this.datasetsStatus.value = res.ok ? '' : `The server could not remove ${dataset.name} (HTTP ${res.status}).`;
        } catch (err) {
            this.datasetsStatus.value = 'The server does not answer.';
        }
        await this.refreshDatasets();
    }

    /** Loads a file the server already has, exactly as if it had been dropped again. */
    openDataset = async (dataset: StoredDataset) => {
        if (this.environmentBusy.peek()) return;
        this.environmentBusy.value = true;
        this.datasetsStatus.value = `Loading ${dataset.name} ...`;
        try {
            if (dataset.kind === 'facade') {
                const problem = await this.openFieldModel(dataset.hash, dataset.name);
                this.datasetsStatus.value = problem ?? '';
                return;
            }
            if (dataset.kind === 'scan') {
                this.datasetsStatus.value = await this.openReconstruction(dataset.hash, dataset.name) ? '' : `The server could not load ${dataset.name}.`;
                return;
            }
            const category = categoryOfKind(dataset.kind);
            const before = this.originUsed(ObstacleCategory.Building);
            const extent = category === ObstacleCategory.Building ? undefined : this.buildingExtent();
            if (category !== ObstacleCategory.Building && !extent) {
                this.datasetsStatus.value = 'Load the buildings first: everything else is placed against them.';
                return;
            }
            if (category === ObstacleCategory.Reconstruction) {
                await this.placeMesh(dataset.hash, dataset.name);
                this.datasetsStatus.value = '';
                return;
            }
            const ground = grounded(category) ? this.groundHashes() : undefined;
            const layer = await this.fetchLayer(dataset.hash, category, { extent, ground });
            this.datasetsStatus.value = layer ? '' : `The server could not load ${dataset.name}.`;
            if (layer) {
                await this.followUp(dataset.hash, category, extent, ground);
                await this.followBuildings(before);
            }
        } catch (err) {
            console.warn(`Could not load ${dataset.name}:`, err);
            this.datasetsStatus.value = `Could not load ${dataset.name}. Is the simulation server running?`;
        } finally {
            this.environmentBusy.value = false;
        }
    }

    /** Tries again to fetch a layer the server did not have, or did not answer for. */
    reloadLayer = async (layer: EnvironmentLayer) => {
        const kept: Partial<EnvironmentLayerDescriptor> = layer.kept ?? {};
        if (await this.fetchLayer(layer.hash, layer.category, kept, kept))
            this.environmentStatus.value = '';
        else
            this.environmentStatus.value = `The server does not have ${layer.name}.`;
    }

    /**
     * Decodes a layer blob and puts it in the scene, replacing a layer of the same dataset.
     *
     * The first georeferenced layer fixes the scene's origin and, with it, the site: the
     * buildings are true to the compass, so from here on the scene's axes are too.
     */
    addLayerFromBlob = (bytes: Uint8Array, descriptor?: Partial<EnvironmentLayerDescriptor>,
        source?: LayerSource): EnvironmentLayer | undefined => {
        let layer: EnvironmentLayer;
        try {
            layer = new EnvironmentLayer(new BinaryReader(bytes).readEnvironmentLayer(), bytes);
        } catch (err) {
            console.warn('Could not decode an environment layer:', err);
            return undefined;
        }

        const previous = this.layers.peek().find(x => x.hash === layer.hash && x.category === layer.category);
        layer.extent = source?.extent ?? descriptor?.extent;
        layer.ground = source?.ground ?? descriptor?.ground;
        layer.placement = source ? source.placement : descriptor?.placement;
        layer.cutout = source ? source.cutout : descriptor?.cutout;
        layer.alignment = descriptor?.alignment;
        layer.categoryVisible = this.categorySwitches[layer.category]?.visible.peek() ?? true;
        batch(() => {
            const first = this.geoReference.peek() === undefined;
            if (first)
                this.geoReference.value = { crs: layer.crs, originE: layer.anchorE, originN: layer.anchorN, originH: layer.anchorH };
            layer.place(this.geoReference.peek());

            //The same file again keeps what was set on it: dropping a tile twice must not
            //silently bring back the buildings the user had switched off.
            applyDescriptor(layer, descriptor ?? (previous ? describeLayer(previous) : {}));

            this.layers.value = [...this.layers.peek().filter(x => x !== previous), layer];
            this.obstacles.value = [
                ...this.obstacles.peek().filter(o => o.layer === undefined || o.layer !== previous),
                ...(layer.obstacle ? [layer.obstacle] : []),
            ];
            if (first && !descriptor) this.adoptSiteFromGeoReference();
            if (this.showGuessed.peek()) layer.markGuessed(true);
            //What the user loads is what they want to use. A layer that is only fetched again changes nothing.
            if (!descriptor && !previous && isShared(layer.category)) this.layerSources[layer.category].chosen.value = originOf(layer);
            this.showLayers();
            this.needsRender.value = true;
        });
        return layer;
    }

    //--- city data or scan ---------------------------------------------------------------------------

    /** The source of a category that is simulated, stood on and aligned to. */
    originUsed(category: ObstacleCategory): LayerOrigin {
        return activeOrigin(this.layers.peek(), category, this.layerSources[category]?.chosen.peek() ?? 'city');
    }

    /** False for the source that is not used while both are loaded. */
    isActive(layer: EnvironmentLayer) {
        return !isShared(layer.category) || originOf(layer) === this.originUsed(layer.category);
    }

    /** Draws what is switched on, and of two sources only the one that is used, unless both are asked for. */
    private showLayers() {
        for (const layer of this.layers.peek()) {
            if (!layer.obstacle) continue;
            const visible = this.categorySwitches[layer.category].visible.peek()
                && (this.isActive(layer) || this.layerSources[layer.category].both.peek());
            if (layer.categoryVisible === visible) continue;
            layer.categoryVisible = visible;
            layer.sync();
        }
    }

    /** Uses the city's data or the scan for a category. What stands on it or is aligned to it follows. */
    chooseSource = async (category: ObstacleCategory, origin: LayerOrigin) => {
        const before = this.originUsed(ObstacleCategory.Building);
        batch(() => {
            this.layerSources[category].chosen.value = origin;
            this.showLayers();
            this.needsRender.value = true;
        });
        await this.refreshGrounded();
        await this.followBuildings(before);
    }

    showBothSources = (category: ObstacleCategory, both: boolean) => {
        batch(() => {
            this.layerSources[category].both.value = both;
            this.showLayers();
            this.needsRender.value = true;
        });
    }

    setShowGuessed = (on: boolean) => {
        batch(() => {
            this.showGuessed.value = on;
            for (const layer of this.layers.peek()) layer.markGuessed(on);
            this.needsRender.value = true;
        });
    }

    /** An aligned facade stays on its wall when that wall now comes from the other source. */
    private followBuildings = async (before: LayerOrigin) => {
        if (this.facadeAlignment.peek() && this.originUsed(ObstacleCategory.Building) !== before) await this.alignFacade(true);
    }

    /**
     * Loads the houses, trees and ground of a finished reconstruction, and uses them from now on.
     *
     * An earlier reconstruction of the same place is taken out: both at once would show everything twice.
     */
    openReconstruction = async (hash: string, name: string): Promise<boolean> => {
        const before = this.originUsed(ObstacleCategory.Building);
        const mine = !this.environmentBusy.peek();
        if (mine) this.environmentBusy.value = true;
        this.environmentStatus.value = `Loading ${name} ...`;
        try {
            const held = await this.reconstructionReport(hash);
            const counts: Record<number, number | undefined> = {
                [ObstacleCategory.Building]: held?.buildings, [ObstacleCategory.Tree]: held?.trees, [ObstacleCategory.Terrain]: held?.terrainTriangles,
            };
            const cutout = this.facadeCutout();
            const loaded: EnvironmentLayer[] = [];
            for (const category of sharedCategories) {
                if (counts[category] === 0) continue;
                const layer = await this.fetchLayer(hash, category, { cutout });
                if (layer) loaded.push(layer);
            }
            if (loaded.length === 0) {
                this.environmentStatus.value = `The server does not have ${name}.`;
                return false;
            }
            batch(() => {
                const old = this.layers.peek().filter(l => l.isScan && l.hash !== hash && !l.isMissing
                    && loaded.some(layer => layer.category === l.category && samePlace(layer.envelope, l.envelope)));
                this.takeOut(old);
                for (const layer of loaded) this.layerSources[layer.category].chosen.value = 'scan';
                this.showLayers();
            });
            this.environmentStatus.value = `${name}: ${loaded.map(layer => layer.category === ObstacleCategory.Terrain ? 'the ground'
                : `${layer.objects.length} ${layer.category === ObstacleCategory.Tree ? 'trees' : 'buildings'}`).join(', ')}.`;
            await this.refreshGrounded();
            await this.refreshPlacements();
            await this.followBuildings(before);
            return true;
        } finally {
            if (mine) this.environmentBusy.value = false;
            void this.refreshDatasets();
        }
    }

    private reconstructionReport = async (hash: string): Promise<ReconstructionReport | undefined> => {
        try {
            const res = await fetch(`${location.protocol}//${BackendURI}/simulation/environment/${hash}/report?kind=${categoryKinds[ObstacleCategory.Terrain]}`);
            return res.ok ? (await res.json())?.reconstruction ?? undefined : undefined;
        } catch { return undefined; }
    }

    /** Loads a reconstruction that was finished elsewhere, for example on the command line. */
    uploadReconstruction = async (f: File) => {
        if (this.environmentBusy.peek()) return;
        this.environmentBusy.value = true;
        this.environmentStatus.value = `Reading ${f.name} ...`;
        try {
            const kind = categoryKinds[ObstacleCategory.Terrain];
            const res = await fetch(`${location.protocol}//${BackendURI}/simulation/environment?kind=${kind}&name=${encodeURIComponent(f.name)}`,
                { method: 'post', body: f, headers: { 'Content-Type': 'application/octet-stream' } });
            if (!res.ok) { this.environmentStatus.value = await refusal(res, 'environment import'); return; }
            const { hash, name } = new BinaryReader(new Uint8Array(await res.arrayBuffer())).readEnvironmentLayer();
            await this.openReconstruction(hash, name);
        } catch (err) {
            console.warn('Reconstruction upload failed:', err);
            this.environmentStatus.value = 'The upload failed. Is the simulation server running?';
        } finally {
            this.environmentBusy.value = false;
        }
    }

    private takeOut(layers: EnvironmentLayer[]) {
        this.layers.value = this.layers.peek().filter(l => !layers.includes(l));
        this.obstacles.value = this.obstacles.peek().filter(o => !o.layer || !layers.includes(o.layer));
    }

    removeLayer = (layer: EnvironmentLayer) => this.removeLayers([layer]);

    removeLayers = (layers: EnvironmentLayer[]) => {
        if (layers.some(layer => layer.category === ObstacleCategory.Terrain || layer.category === ObstacleCategory.Building)) {
            const before = this.originUsed(ObstacleCategory.Building);
            queueMicrotask(async () => {
                await this.refreshGrounded();
                if (loadedOrigins(this.layers.peek(), ObstacleCategory.Building).length > 0) await this.followBuildings(before);
            });
        }
        batch(() => {
            this.takeOut(layers);
            this.showLayers();
            //With the last layer goes the reason for an origin. The site stays where it was put.
            if (this.layers.peek().length === 0) {
                this.geoReference.value = undefined;
                this.facadeAlignment.value = undefined;
            }
            this.needsRender.value = true;
        });
    }

    buildingExtent(): number[] | undefined {
        const layers = this.layers.peek();
        const buildings = layers.filter(l => l.category === ObstacleCategory.Building && !l.isMissing && this.isActive(l));
        if (buildings.length === 0) return undefined;
        //A scan ends where its ground ends. A city model has no ground, and its surroundings are wanted too.
        const areas = buildings.flatMap(l => l.isScan
            ? layers.filter(other => other.hash === l.hash && !other.isMissing).map(({ envelope: e }) => [e[0], e[1], e[3], e[4]])
            : [[l.envelope[0] - 50, l.envelope[1] - 50, l.envelope[3] + 50, l.envelope[4] + 50]]);
        return [
            Math.min(...areas.map(a => a[0])), Math.min(...areas.map(a => a[1])),
            Math.max(...areas.map(a => a[2])), Math.max(...areas.map(a => a[3])),
        ].map(v => Math.round(v * 100) / 100);
    }

    groundHashes(): string[] {
        const loaded = this.layers.peek().filter(l => !l.isMissing && this.isActive(l));
        //One file holds the ground and the houses of a scan, so its hash does not say which is meant.
        const names = (category: ObstacleCategory) => loaded.filter(l => l.category === category)
            .map(l => l.isScan ? `${l.hash}:${categoryKinds[category]}` : l.hash);
        return [...names(ObstacleCategory.Terrain), ...names(ObstacleCategory.Building)];
    }

    layerQuery(source: LayerSource, check?: string[], category?: ObstacleCategory) {
        const { extent, ground, placement, cutout } = source;
        const crs = this.geoReference.peek()?.crs ?? this.layers.peek().find(l => l.crs)?.crs ?? '';
        let query = category !== undefined ? `&kind=${categoryKinds[category]}` : '';
        if (placement) query += `&placement=${encodeURIComponent(JSON.stringify(placement))}`;
        if (cutout) query += `&cutout=${encodeURIComponent(JSON.stringify(cutout))}`;
        if (extent) query += `&extent=${extent.join(',')}`;
        if (ground && ground.length > 0) query += `&ground=${ground.join(',')}`;
        if (check && check.length > 0) query += `&check=${check.join(',')}`;
        if ((extent || ground || placement || category !== undefined) && crs) query += `&crs=${encodeURIComponent(crs)}`;
        return query;
    }

    fetchReport = async (layer: EnvironmentLayer) => {
        const check = layer.category === ObstacleCategory.Terrain
            ? this.layers.peek().filter(l => l.category === ObstacleCategory.Building && !l.isMissing && this.isActive(l)).map(l => l.hash)
            : undefined;
        try {
            const res = await fetch(`${location.protocol}//${BackendURI}/simulation/environment/${layer.hash}/report?${this.layerQuery(layer, check, layer.category).slice(1)}`);
            if (res.ok) layer.report.value = await res.json();
        } catch (err) {
            console.warn(`No report for ${layer.name}:`, err);
        }
    }

    fetchLayer = async (hash: string, category: ObstacleCategory, source: LayerSource, descriptor?: Partial<EnvironmentLayerDescriptor>) => {
        try {
            const res = await fetch(`${location.protocol}//${BackendURI}/simulation/environment/${hash}?${this.layerQuery(source, undefined, category).slice(1)}`);
            if (!res.ok) return undefined;
            const layer = this.addLayerFromBlob(new Uint8Array(await res.arrayBuffer()), descriptor, source);
            if (layer) this.fetchReport(layer);
            return layer;
        } catch (err) {
            console.warn(`Could not fetch ${categoryKinds[category]} ${hash}:`, err);
            return undefined;
        }
    }

    refreshGrounded = async () => {
        const ground = this.groundHashes();
        for (const layer of this.layers.peek()) {
            if (!grounded(layer.category) || layer.isMissing || layer.isScan) continue;
            if ((layer.ground ?? []).join(',') === ground.join(',')) continue;
            await this.fetchLayer(layer.hash, layer.category, { extent: layer.extent, ground }, describeLayer(layer));
        }
    }

    //--- the facade's box ----------------------------------------------------------------------------

    /** The box the facade model fills, on the map, and where the scene's origin was when it was measured. */
    private facadeBox: { box: LayerCutout; at: GeoReference } | undefined;
    /** Cutting takes a request per layer. They run one after the other, and only the newest box counts. */
    private cutting: Promise<void> = Promise.resolve();
    private cutTurn = 0;

    /** The box as the scene lies on the map now. The facade stands still in the scene, so on the map its box moves along. */
    private facadeCutout(): LayerCutout | undefined {
        const origin = this.geoReference.peek();
        if (!this.facadeBox || !origin) return undefined;
        const { box, at } = this.facadeBox;
        const unmoved = (['originE', 'originN', 'originH', 'rotation'] as const).every(key => (at[key] ?? 0) === (origin[key] ?? 0));
        return unmoved ? box : moveCutout(box, at, origin);
    }

    /** Easting and northing of an aligned facade. */
    facadePlace(): number[] | undefined {
        const box = this.facadeCutout();
        return box && [box.e, box.n];
    }

    private setFacadeBox(cutout: LayerCutout | undefined) {
        const origin = this.geoReference.peek();
        this.facadeBox = cutout && origin ? { box: { ...cutout, objects: undefined }, at: origin } : undefined;
    }

    /**
     * Takes the box the facade model fills out of its building, out of every reconstruction and out
     * of everything from a scan, or puts everything back when there is none.
     *
     * Only the box: the rest of the building stays and keeps shading the plants. When the server
     * cannot do it, the whole facade building stays out of the simulation as before.
     */
    private cutFacadeOut = (): Promise<void> => {
        const turn = ++this.cutTurn;
        this.cutting = this.cutting.then(() => this.applyCutout(turn))
            .catch(err => console.warn('The facade could not be cut out:', err));
        return this.cutting;
    }

    private applyCutout = async (turn: number) => {
        const box = this.facadeCutout();
        for (const layer of this.layers.peek()) {
            if (turn !== this.cutTurn) return;
            if (layer.isMissing || layer.isUnplaced) continue;
            const whole = layer.isScan || layer.category === ObstacleCategory.Reconstruction;
            const ids = !whole && layer.category === ObstacleCategory.Building ? layer.facadeIds() : undefined;
            const applies = box !== undefined && (whole || (ids !== undefined && ids.length > 0));
            const cutout = applies ? { ...box!, objects: ids } : undefined;
            if (JSON.stringify(cutout) === JSON.stringify(layer.cutout)) continue;
            const source = { extent: layer.extent, ground: layer.ground, placement: layer.placement, cutout };
            if (!await this.fetchLayer(layer.hash, layer.category, source, describeWithCutout(layer, cutout)))
                this.facadeAlignStatus.value = `The facade could not be cut out of ${layer.name}. Its facade building is not simulated.`;
        }
    }

    /** Marks a building as the one that carries the facade, or takes the mark away. */
    markFacade = async (layer: EnvironmentLayer, item: EnvironmentObject, facade: boolean) => {
        layer.setFacade(item, facade);
        //With an aligned facade only its box is cut out; without the mark the hole closes.
        if (this.facadeBox) await this.cutFacadeOut();
    }

    setCategoryVisible = (category: ObstacleCategory, visible: boolean) => {
        batch(() => {
            this.categorySwitches[category].visible.value = visible;
            this.showLayers();
            this.needsRender.value = true;
        });
    }

    /** Moves the scene origin and redraws every layer at its new offset. */
    setGeoReference = (next: GeoReference) => {
        this.placeLayers(next);
        if (this.facadeBox) void this.cutFacadeOut();
    }

    private placeLayers(next: GeoReference) {
        batch(() => {
            this.geoReference.value = next;
            for (const layer of this.layers.peek()) layer.place(next);
            this.needsRender.value = true;
        });
    }

    /**
     * Puts the scene origin at an object: the middle of its footprint, at its lowest point.
     *
     * The field and a loaded facade model stand at the origin, so this is "the facade is at this
     * building" until the facade can be aligned to it properly.
     */
    setOriginToObject = (layer: EnvironmentLayer, item: EnvironmentObject) => {
        const o = layer.obstacle;
        if (!o?.meshData || !o.groups) return;
        const box = groupBounds(o.meshData, o.groups, item.index);
        //Mesh space is anchor-relative scene axes: +X east, +Y up, -Z north.
        this.setGeoReference({
            crs: layer.crs,
            originE: round2(layer.anchorE + (box.min.x + box.max.x) * 0.5),
            originN: round2(layer.anchorN - (box.min.z + box.max.z) * 0.5),
            originH: round2(layer.anchorH + box.min.y),
            rotation: this.geoReference.peek()?.rotation ?? 0,
        });
    }

    /**
     * WGS84 position of the scene origin, or undefined when no layer knows where it is.
     *
     * The server converts each layer's ANCHOR exactly. The origin is at most a few hundred
     * metres from it, so the remainder is taken on the local tangent plane - good to well under
     * a metre at that distance, and the sun does not notice a kilometre.
     */
    originLatLon(): { latitude: number; longitude: number } | undefined {
        const origin = this.geoReference.peek();
        const layer = this.layers.peek().find(x => Number.isFinite(x.latitude) && Number.isFinite(x.longitude));
        if (!origin || !layer) return undefined;
        const metresPerDegree = 111_320;
        return {
            latitude: layer.latitude + (origin.originN - layer.anchorN) / metresPerDegree,
            longitude: layer.longitude + (origin.originE - layer.anchorE) / (metresPerDegree * Math.cos(layer.latitude * Math.PI / 180)),
        };
    }

    /**
     * Takes the site from the georeference: where the origin is, how high, and which way is north.
     *
     * A georeferenced dataset is true to the compass - east is +X and north is -Z - which is the
     * `Backward` terrain orientation with no base rotation. Returns false, and changes nothing,
     * when the coordinate system is not one the server can place on the globe.
     */
    adoptSiteFromGeoReference = (): boolean => {
        const position = this.originLatLon();
        const origin = this.geoReference.peek();
        if (!position || !origin) return false;
        batch(() => {
            this.latitude.value = +position.latitude.toFixed(6);
            this.longitude.value = +position.longitude.toFixed(6);
            this.altitude.value = +(origin.originH + this.verticalDatumOffset.peek()).toFixed(2);
            this.azimuthBase.value = +(((origin.rotation ?? 0) % 360 + 360) % 360).toFixed(3);
            this.azimuthOffset.value = AZIMUTH_BACKWARD;
            //The zone belongs to the old coordinates until the server derives the new one.
            this.siteTimeZone.value = undefined;
        });
        return true;
    }

    /**
     * Points the camera at a box, keeping the direction it is looking from.
     *
     * Needed because an imported layer is nowhere near the field the camera starts on: a city
     * tile is hundreds of metres across and the default view shows ten.
     */
    frameBounds = (min: { x: number; y: number; z: number }, max: { x: number; y: number; z: number }) => {
        const renderer = activeRenderer.current;
        if (!renderer) return;
        const pose = renderer.getCameraPose();
        const target = { x: (min.x + max.x) * 0.5, y: (min.y + max.y) * 0.5, z: (min.z + max.z) * 0.5 };
        const radius = Math.max(0.5, 0.5 * Math.hypot(max.x - min.x, max.y - min.y, max.z - min.z));
        let dx = pose.position.x - pose.target.x, dy = pose.position.y - pose.target.y, dz = pose.position.z - pose.target.z;
        let length = Math.hypot(dx, dy, dz);
        //Looking straight down or from nowhere: fall back to a three-quarter view from the south.
        if (!(length > 1e-6) || Math.abs(dy) / length > 0.98) { dx = 0.35; dy = 0.55; dz = 0.75; length = Math.hypot(dx, dy, dz); }
        const distance = radius / Math.tan(pose.fovY * Math.PI / 360) * 1.15;
        renderer.setCameraPose({
            ...pose, target,
            position: { x: target.x + dx / length * distance, y: target.y + dy / length * distance, z: target.z + dz / length * distance },
            far: Math.max(pose.far, this.cameraFar.peek(), distance * 2.5),
        });
    }

    frameLayer = (layer: EnvironmentLayer) => {
        const o = layer.obstacle;
        if (!o) return;
        //Envelope is easting, northing, height; the scene is +X east, +Y up, -Z north.
        this.frameMeshBox(o,
            { x: layer.envelope[0] - layer.anchorE, y: layer.envelope[2] - layer.anchorH, z: -(layer.envelope[4] - layer.anchorN) },
            { x: layer.envelope[3] - layer.anchorE, y: layer.envelope[5] - layer.anchorH, z: -(layer.envelope[1] - layer.anchorN) });
    }

    frameObject = (layer: EnvironmentLayer, item: EnvironmentObject) => {
        const o = layer.obstacle;
        if (!o?.meshData || !o.groups) return;
        const box = groupBounds(o.meshData, o.groups, item.index);
        this.frameMeshBox(o, box.min, box.max);
    }

    private frameMeshBox(o: Obstacle, min: { x: number; y: number; z: number }, max: { x: number; y: number; z: number }) {
        const turn = o.rotationY.peek(), ox = o.px.peek(), oy = o.py.peek(), oz = o.pz.peek();
        let minX = Infinity, minZ = Infinity, maxX = -Infinity, maxZ = -Infinity;
        for (const x of [min.x, max.x])
            for (const z of [min.z, max.z]) {
                const p = rotateY(x, z, turn);
                minX = Math.min(minX, p.x); maxX = Math.max(maxX, p.x);
                minZ = Math.min(minZ, p.z); maxZ = Math.max(maxZ, p.z);
            }
        this.frameBounds({ x: ox + minX, y: oy + min.y, z: oz + minZ }, { x: ox + maxX, y: oy + max.y, z: oz + maxZ });
    }

    loadSiteReference = async (f: File) => {
        try {
            const reference = readSiteReference(JSON.parse(await f.text()));
            if (!reference) {
                this.facadeAlignStatus.value = `${f.name} has no georeference block with latitude and longitude.`;
                return;
            }
            this.facadeReference.value = reference;
            this.facadeAlignStatus.value = `Reference from ${f.name}${reference.label ? ` (${reference.label})` : ''}.`;
        } catch (err) {
            this.facadeAlignStatus.value = `${f.name} is not a JSON site reference.`;
        }
    }

    /**
     * The buildings and the position the facade belongs to, as the server wants them.
     *
     * With `stay` it belongs where it stands, whatever is marked: the marks in the other source may be old, and
     * a marked building without a position is aligned along its longest wall.
     */
    private facadeWhere(stay = false) {
        const buildings = this.layers.peek().filter(layer => layer.category === ObstacleCategory.Building && !layer.isMissing && this.isActive(layer));
        if (buildings.length === 0) return undefined;
        const reference = this.facadeReference.peek();
        const marked = stay && this.facadeCutout() ? [] : buildings.map(layer => ({ Hash: layer.hash, Ids: layer.facadeIds() })).filter(b => b.Ids.length > 0);
        const now = marked.length === 0 && (reference.latitude === undefined || reference.longitude === undefined) ? this.facadeCutout() : undefined;
        return {
            Hashes: buildings.map(layer => layer.hash),
            Crs: this.geoReference.peek()?.crs || null,
            Latitude: reference.latitude ?? null,
            Longitude: reference.longitude ?? null,
            Easting: now?.e ?? null,
            Northing: now?.n ?? null,
            Facing: reference.facing ?? now?.bearing ?? null,
            Buildings: marked,
        };
    }

    /**
     * Puts the buildings where the facade model's wall is one of theirs.
     *
     * With the buildings known, the model's unit is looked at again: a wall of 38 m beside a model
     * of 3,774 units settles what the model alone cannot. Afterwards the box the model fills is cut
     * out of the building, so that its wall does not stand among the trays.
     */
    alignFacade = async (stay = false) => {
        if (this.facadeAlignBusy.peek()) return;
        const loaded = () => this.obstacles.peek().find(o => o.category === ObstacleCategory.Facade && o.meshData);
        const where = this.facadeWhere(stay);
        if (!loaded()) { this.facadeAlignStatus.value = 'Load the facade model on the Terrain tab first.'; return; }
        if (!where) { this.facadeAlignStatus.value = 'Load the buildings first.'; return; }
        this.facadeAlignBusy.value = true;
        this.facadeAlignStatus.value = 'Aligning ...';
        try {
            if (this.fieldModelHash.peek()) {
                const problem = await this.readFieldModel({ Where: where, Current: this.fieldModelFrame.peek() });
                if (problem) console.warn('The unit of the facade model was not checked:', problem);
            }
            const mesh = loaded()?.meshData;
            const shape = mesh && facadeShape(mesh.positions, mesh.indices);
            if (!shape) { this.facadeAlignStatus.value = 'The facade model has no surface facing +Z.'; return; }
            const layers = this.layers.peek().filter(layer => !layer.isMissing);
            const body = {
                ...where,
                Facade: {
                    MinX: shape.minX, MaxX: shape.maxX, PlaneZ: shape.planeZ,
                    MinY: shape.minY, MaxY: shape.maxY, MinZ: shape.minZ, MaxZ: shape.maxZ,
                },
                Terrain: layers.filter(layer => layer.category === ObstacleCategory.Terrain && this.isActive(layer)).map(layer => layer.hash),
                Extent: this.buildingExtent(),
            };
            const res = await fetch(`${location.protocol}//${BackendURI}/simulation/environment/align`,
                { method: 'post', body: JSON.stringify(body), headers: { 'Content-Type': 'application/json' } });
            if (!res.ok) { this.facadeAlignStatus.value = await refusal(res, 'facade alignment'); return; }
            const result = FacadeAlignment.from(await res.json());
            batch(() => {
                this.placeLayers(result.geoReference);
                const layer = layers.find(x => x.hash === result.layerHash && x.category === ObstacleCategory.Building);
                const item = layer?.objects.find(o => o.info.id === result.buildingId);
                if (layer && item && !item.facade.peek()) layer.setFacade(item, true);
                this.adoptSiteFromGeoReference();
                this.facadeAlignment.value = result;
                this.facadeAlignStatus.value = '';
            });
            this.setFacadeBox(result.cutout);
            await this.cutFacadeOut();
        } catch (err) {
            console.warn('Facade alignment failed:', err);
            this.facadeAlignStatus.value = 'The alignment request failed. Is the simulation server running?';
        } finally {
            this.facadeAlignBusy.value = false;
        }
    }

    /**
     * Makes the facade model as wide as its piece of wall, or gives it back its own size.
     *
     * One factor for the whole model: trays, soil and seeds move together, plants stay in metres.
     */
    fitFacade = async (on: boolean) => {
        const factor = this.facadeAlignment.peek()?.sizeFactor;
        const frame = this.fieldModelFrame.peek();
        if (this.facadeAlignBusy.peek() || (on && factor === undefined)) return;
        const fit = on ? Math.min(MAX_FIT, Math.max(MIN_FIT, +(frame.fit * factor!).toFixed(5))) : 1;
        this.facadeAlignBusy.value = true;
        this.facadeAlignStatus.value = 'Changing the size ...';
        let problem: string | undefined;
        try { problem = await this.readFieldModel({ Frame: { ...frame, fit } }); }
        catch (err) {
            console.warn('Changing the facade size failed:', err);
            problem = 'The size could not be changed. Is the simulation server running?';
        }
        finally { this.facadeAlignBusy.value = false; }
        this.facadeAlignStatus.value = problem ?? '';
        if (!problem) await this.alignFacade();
    }

    frameField = () => {
        this.frameBounds({ x: 0, y: 0, z: 0 }, { x: this.fieldSizeX.peek(), y: 2, z: this.fieldSizeZ.peek() });
    }

    /**
     * Rebuilds the environment a stored request or a saved session names.
     *
     * Each layer is fetched by the hash of its dataset. One the server no longer holds is kept
     * as a placeholder rather than dropped: the user should see that the run had surroundings,
     * and what to load to get them back.
     */
    restoreEnvironment = async (geo: any, layers: any, blobs?: Map<string, Uint8Array>, sources?: any) => {
        const previous = this.layers.peek();
        batch(() => {
            this.layers.value = [];
            this.obstacles.value = this.obstacles.peek().filter(o => !o.layer);
            //A stored request spells it OriginE, a saved session originE.
            this.facadeAlignment.value = undefined;
            this.facadeBox = undefined;
            const e = geo?.OriginE ?? geo?.originE, n = geo?.OriginN ?? geo?.originN;
            this.geoReference.value = Number.isFinite(e) && Number.isFinite(n)
                ? { crs: geo.Crs ?? geo.crs ?? '', originE: e, originN: n, originH: geo.OriginH ?? geo.originH ?? 0, rotation: geo.Rotation ?? geo.rotation ?? 0 }
                : undefined;
        });
        if (!Array.isArray(layers) || layers.length === 0) return;

        for (const item of layers) {
            const hash: string = item.Hash ?? item.hash ?? '';
            const descriptor: Partial<EnvironmentLayerDescriptor> = {
                visible: item.visible ?? true,
                simulate: item.Simulate ?? item.simulate ?? true,
                hidden: item.hidden ?? [],
                excluded: item.Excluded ?? item.excluded ?? [],
                facade: item.FacadeBuildings ?? item.facade ?? [],
                extent: item.Extent ?? item.extent ?? undefined,
                ground: item.Ground ?? item.ground ?? undefined,
                placement: readPlacement(item.Placement ?? item.placement),
                cutout: readCutout(item.Cutout ?? item.cutout),
                alignment: item.alignment ?? undefined,
                scan: item.scan ?? undefined,
            };
            const same = (a: unknown, b: unknown) => JSON.stringify(a ?? null) === JSON.stringify(b ?? null);
            const category = categoryOfKind(item.Kind ?? item.kind);
            const name: string = item.Name ?? item.name ?? 'environment';
            if (category === ObstacleCategory.Reconstruction && !descriptor.placement) {
                this.layers.value = [...this.layers.peek(), EnvironmentLayer.unplaced(hash, name, category,
                    descriptor.alignment ?? { state: 'rejected', message: 'It has no placement.' })];
                continue;
            }
            let bytes = blobs?.get(`${hash}:${categoryKinds[category]}`) ?? blobs?.get(hash)
                ?? previous.find(x => x.hash === hash && x.category === category && same(x.extent, descriptor.extent) && same(x.ground, descriptor.ground)
                    && same(x.placement, descriptor.placement) && same(x.cutout, descriptor.cutout))?.blob;
            if (!bytes && hash) {
                try {
                    const res = await fetch(`${location.protocol}//${BackendURI}/simulation/environment/${hash}?${this.layerQuery(descriptor, undefined, category).slice(1)}`);
                    if (res.ok) bytes = new Uint8Array(await res.arrayBuffer());
                } catch (err) {
                    console.warn(`Could not fetch environment layer ${hash}:`, err);
                }
            }
            const layer = bytes ? this.addLayerFromBlob(bytes, descriptor) : undefined;
            if (layer) this.fetchReport(layer);
            else
                this.layers.value = [...this.layers.peek(),
                    EnvironmentLayer.missing(hash, name, category, descriptor)];
        }
        for (const category of sharedCategories) {
            const saved = sources?.[category];
            const source = this.layerSources[category];
            const chosen: LayerOrigin | undefined = saved ? (saved.chosen === 'city' ? 'city' : 'scan') : readOrigin(this.layers.peek(), category);
            if (chosen) source.chosen.value = chosen;
            source.both.value = saved?.both ?? false;
        }
        this.showLayers();
        const cut = this.layers.peek().find(l => l.cutout ?? l.kept?.cutout);
        this.setFacadeBox(cut?.cutout ?? cut?.kept?.cutout);
    }

    run = async() => {
        if (this.computing.peek())
            hubConnection.invoke("abort");
        else
        {
            this.simHoursPerTick = this.hoursPerTick.peek();
            //console.log(this.scene);
            batch(() => {
                this.computing.value = true;
                this.playing.value = PlayState.ForwardWaiting;
                this.playPointer.value = 0;
                this.renderer.value = "";
                this.historySize.value = 0;
                this.historyCount.value = 0;
                lastReceivedIndex = -1;
                this.historyLimitHit.value = false;
                this.runId.value = '';
                //A new run's measurement has not arrived yet; leaving the old one would colour
                //the obstacles by numbers that belong to a scene that no longer exists.
                this.obstacleLight.value = undefined;
                this.obstacleLightMeta.value = undefined;
                this.obstacleLightSelection.value = undefined;
                this.evictedFrames.value = 0;
            });
            refreshHistoryBudget();
            //The stored id has to go at the same moment the signal does. A reload in the window
            //between asking for a run and `runStarted` arriving would otherwise resubscribe to
            //the PREVIOUS run and stream its frames into this one's empty history.
            try { sessionStorage.removeItem('agro.runId'); } catch { /* private mode */ }
            this.history.length = 0;
            this.archiveMeasurement = undefined;
            clearSceneCache();
            resetCompression();
            if (hubConnection.state !== SignalR.HubConnectionState.Connected)
                await start();

            if (hubConnection.state == SignalR.HubConnectionState.Connected)
            {
                try { await this.ensureFieldModel(); }
                catch (err) {
                    console.error('The facade model could not be loaded:', err);
                    batch(() => {
                        this.fieldModelMessage.value = (err as any)?.message ?? String(err);
                        this.computing.value = false;
                        this.renderer.value = "error";
                    });
                    return;
                }
                console.log(this.requestBody());
                const prepared = await fetch(`${location.protocol}//${BackendURI}/simulation/upload`, {
                    body: JSON.stringify(this.requestBody()),
                    method: 'post',
                    headers: {
                        Accept: 'application/json',
                        'Content-Type': 'application/json'
                    }
                });

                const preparedID = await prepared.text();
                if (preparedID?.length > 0)
                    hubConnection.invoke("start", preparedID).catch(e => {
                        console.error(e);
                        batch(() => {
                            this.computing.value = false;
                            this.renderer.value = "error";
                        });
                    });
                // hubConnection.invoke("run", this.requestBody()).catch(e => {
                //     console.error(e);
                //     batch(() => {
                //         this.computing.value = false;
                //         this.renderer.value = "error";
                //     });
                // });
                this.previewRequest.value = true;
            }
            else
                this.computing.value = false;
        }
    }

    play = async(state: PlayState) => {
        if (state != PlayState.Forward || this.playPointer.peek() < this.history.length - 1)
            this.playing.value = state;
        else
            this.playing.value = PlayState.ForwardWaiting;
    }

    clearSeeds = (fieldIndex = -1) => {
        if (fieldIndex >= 0)
        {
            const remove : number[] = [];
            const keep : Seed[] = [];
            const src = this.seeds.peek();
            src.forEach((s, i) => {
                if (s.fieldIndex.peek() == fieldIndex)
                    remove.push(i);
                else
                    keep.push(s);
            });
            this.seeds.value = keep;
        }
        else
            this.seeds.value = [ ];
        this.needsRender.value = true;
    }

    batchTerrainsClear(pattern: string) {
        if (pattern?.length > 0 && this.terrainList?.length > 0)
        {
            const fieldIndexesToRemove = new Set<number>();
            for(let i = 0; i < this.terrainList.length; ++i)
                if (this.terrainList[i].id?.match(pattern))
                    fieldIndexesToRemove.add(i);

            const remove : number[] = [];
            const keep : Seed[] = [];
            const src = this.seeds.peek();
            src.forEach((s, i) => {
                if (fieldIndexesToRemove.has(s.fieldIndex.peek()))
                    remove.push(i);
                else
                    keep.push(s);
            });
            this.seeds.value = keep;
            this.needsRender.value = true;
        }
    }

    pushRndSeed = (count?: number) => {
        const species = this.species.peek().filter(s => s.includeInRndGen.value);
        if (species.length == 0)
            console.error("No species selected for random seeding");
        else if (count)
        {
            if (count >= 1)
            {
                const result : Seed[] = [];
                if (this.terrainList?.length > 0)
                {
                    for(let t = 0; t < this.terrainList.length; ++t)
                        for(let i = 0; i < count; ++i)
                            result.push(Seed.rndItem(species, 0, t));
                }
                else
                {
                    for(let i = 0; i < count; ++i)
                        result.push(Seed.rndItem(species));
                }
                this.seeds.value = [ ...this.seeds.peek(), ...result]
            }
            else
                this.seeds.value = [ ...this.seeds.peek(), Seed.rndItem(species)]
        }
    };

    pushSeedRaster = (dist: number) => {
        const result : Seed[] = [];
        const species = this.species.peek().filter(s => s.includeInRndGen.value);
        if (species.length == 0)
            console.error("No species selected for random seeding");
        else
            batch(() => {
                if (this.terrainList?.length > 0)
                {
                    for(let i = 0; i < this.terrainList.length; ++i)
                    {
                        const terrain = this.terrainList[i];

                        if (terrain instanceof MeshTerrainItem)
                        {
                            const principatDir = terrain.principalDir;
                            const secondaryDir = terrain.secondaryDir;
                            const sx = terrain.principalSize;
                            const sz = terrain.secondarySize;
                            const xCount = Math.max(1, Math.round(sx / dist));
                            const zCount = Math.max(1, Math.round(sz / dist));
                            const xDist = sx / xCount;
                            const zDist = sz / zCount;
                            const xStart = xDist * 0.5;
                            const start = addScaled2(vec2(principatDir.x * xStart, principatDir.y * xStart), secondaryDir, zDist * 0.5);
                            for(let x = 0; x < xCount; ++x)
                            {
                                const mx = x * xDist;
                                for(let z = 0; z < zCount; ++z)
                                {
                                    const stepped = addScaled2(vec2(principatDir.x * mx, principatDir.y * mx), secondaryDir, z * zDist);
                                    const pos = { x: stepped.x + start.x, y: stepped.y + start.y };
                                    result.push(new Seed(species[Math.floor(Math.random() * species.length)].name.peek(), pos.x, Math.max(0, terrain.sy() - 0.02), pos.y, i, false));
                                }
                            }
                        }
                        else
                        {
                            const sx = terrain.sx();
                            const sz = terrain.sz();
                            const xCount = Math.max(1, Math.round(sx / dist));
                            const zCount = Math.max(1, Math.round(sz / dist));
                            const xDist = sx / xCount;
                            const zDist = sz / zCount;
                            const xStart = xDist * 0.5;
                            const zStart = zDist * 0.5;
                            for(let x = 0; x < xCount; ++x)
                                for(let z = 0; z < zCount; ++z)
                                    result.push(new Seed(species[Math.floor(Math.random() * species.length)].name.peek(), xStart + x * xDist, -0.02, zStart + z * zDist, i, false));
                        }
                    }
                }
                else
                {
                    const xCount = Math.max(1, Math.round(this.fieldSizeX.value / dist));
                    const zCount = Math.max(1, Math.round(this.fieldSizeZ.value / dist));
                    const xDist = this.fieldSizeX.value / xCount;
                    const zDist = this.fieldSizeZ.value / zCount;
                    const xHalf = xDist * 0.5;
                    const zHalf = zDist * 0.5;
                    for(let x = 0; x < xCount; ++x)
                        for(let z = 0; z < zCount; ++z)
                            result.push(new Seed(species[Math.floor(Math.random() * species.length)].name.peek(), xHalf + x * xDist, -0.02, zHalf + z * zDist, 0, false));
                }
                this.seeds.value = [ ...this.seeds.value, ...result];
            });
    }

    removeSeedAt = (i : number) => {
        const seeds = this.seeds.peek();
        if (i >= 0 && i < seeds.length)
            seeds.splice(i, 1);
        this.seeds.value = [...seeds];
        this.needsRender.value = true;
    };

    pushRndSpecies = () => {
        this.species.value = [ ...this.species.peek(), new Species()]
    };

    removeSpeciesAt = (i : number) => {
        const species = this.species.peek();
        if (i >= 0 && i < species.length && species.length > 1) {
            //The [0] this used to end with was vestigial - copied from removeSeedAt, which
            //actually needed the removed element. splice does the work.
            species.splice(i, 1);
        }
        this.species.value = [...species];
    };

    clearHovers = (src: BaseRequestObject[], except: BaseRequestObject | undefined) => {
        src.forEach((x : BaseRequestObject) => {
            if (x !== except)
            {
                switch (x.state.peek()) {
                    case "hover": x.unhover(); break;
                    case "selecthover": x.select(); break;
                }
            }
        });
    };

    clearSeedHovers = (except: Seed | undefined) => this.clearHovers(this.seeds.peek(), except);
    clearObstacleHovers = (except: Obstacle | undefined) => this.clearHovers(this.obstacles.peek(), except);
    clearTerrainHovers = (except: ITerrainItem | undefined) => this.clearHovers(this.terrainList, except);

    clearSelects = (src: BaseRequestObject[], except: Seed | Obstacle | ITerrainItem | undefined) => {
        src.forEach((s : BaseRequestObject) => {
            if (s !== except)
                switch(s.state.peek()) {
                    case "select":
                    case "selecthover": s.unhover();
                }
        });
    };

    clearSeedSelects = (except: Seed | undefined) => this.clearSelects(this.seeds.peek(), except);
    clearObstacleSelects = (except: Obstacle | undefined) => this.clearSelects(this.obstacles.peek(), except);
    clearTerrainSelects = (except: ITerrainItem | undefined) => this.clearSelects(this.terrainList, except);

    clearGrabs = (src: BaseRequestObject[], except: Seed | Obstacle | undefined) => {
        src.forEach((s : BaseRequestObject) => {
            if (s !== except)
                if (s.state.peek() == "grab")
                    s.ungrab("select");
        });
    };

    clearSeedGrabs = (except: Seed | undefined) => this.clearGrabs(this.seeds.peek(), except);
    clearObstacleGrabs = (except: Obstacle | undefined) => this.clearGrabs(this.obstacles.peek(), except);

    pushRndObstacle = () => { this.obstacles.value = [ ...this.obstacles.peek(), Obstacle.rndObstacle()] };

    removeObstacleAt = (i : number) => {
        const obstacles = this.obstacles.peek();
        if (i >= 0 && i < obstacles.length)
            obstacles.splice(i, 1);

        this.obstacles.value = [...obstacles];
        this.needsRender.value = true;
    };

    archiveMeasurement: Blob | undefined;

    save = async () => {
        try { await this.saveArchive(); }
        catch (error) {
            if (error instanceof DOMException && error.name === 'AbortError') return;
            console.error('Could not save run:', error);
            alert(`Could not save the complete run: ${error instanceof Error ? error.message : String(error)}`);
        }
    };

    private saveArchive = () => saveRunArchive(async () => {
        const runId = this.runId.peek();
        if (runId && await syncTimelineToIndex(runId, false) === 0 && this.history.length > 0)
            throw new Error('Could not verify the saved run index. Please retry the save.');
        if (runId !== this.runId.peek()) throw new Error('The selected run changed while saving. Please retry.');
        const revision = frameRevisions.get(runId) ?? '0';
        const data = {
            hoursPerTick: this.hoursPerTick.peek(),
            totalHours: this.totalHours.peek(),
            fieldResolution: this.fieldResolution.peek(),
            fieldSizeX: this.fieldSizeX.peek(),
            fieldSizeZ: this.fieldSizeZ.peek(),
            fieldSizeD: this.fieldSizeD.peek(),
            terrainList: this.terrainList.map(item => item.save()),
            terrainTimestamp: this.terrainTimestamp.value,
            initNumber: this.initNumber.peek(),
            randomize: this.randomize.peek(),
            renderMode: this.renderMode.peek(),
            initialDate: this.initialDate.peek(),
            latitude: this.latitude.peek(),
            longitude: this.longitude.peek(),
            altitude: this.altitude.peek(),
            azimuthBase: this.azimuthBase.peek(),
            azimuthOffset: this.azimuthOffset.peek(),
            siteTimeZone: this.siteTimeZone.peek(),
            //The weather the run actually ran under, so a reloaded session previews the same sky
            //rather than falling back to a clear one. A plain array: JSON has no typed arrays.
            weather: this.weather.peek() ? Array.from(this.weather.peek()!) : undefined,
            leafAreaIndexObstacles: this.leafAreaIndexObstacles.peek(),
            leafAreaIndexSensors: this.leafAreaIndexSensors.peek(),
            leafAreaIndexDepth: this.leafAreaIndexDepth.peek(),
            leafAreaIndexBandHeight: this.leafAreaIndexBandHeight.peek(),
            lighting: this.lightingOptions(),
            //Its own key rather than a member of `lighting`; see the signal's comment. Older
            //sessions simply lack it and restore to the default.
            lightSky: this.lightSky.peek(),
            viewportBackend: this.viewportBackend.peek(),
            downloadRoots: this.downloadRoots.peek(),
            exactPreview: this.exactPreview.peek(),

            species: this.species.value.map(s => s.save()),
            behaviors: this.behaviors.value,

            seedsPerField: this.seedsPerField.peek(),
            seedsOptimalDistance: this.seedsOptimalDistance.peek(),
            seeds: this.seeds.value.map(s => s.save()),

            //Environment layers are saved below, as their blob: saving their mesh here would
            //write a city tile out as a JSON array of numbers and lose what each object is.
            obstacles: this.obstacles.value.filter(o => !o.layer).map(o => o.save()),
            environment: {
                geoReference: this.geoReference.peek(),
                categories: Object.fromEntries(Object.entries(this.categorySwitches)
                    .map(([category, s]) => [category, { visible: s.visible.peek(), simulate: s.simulate.peek() }])),
                sources: Object.fromEntries(Object.entries(this.layerSources)
                    .map(([category, s]) => [category, { chosen: s.chosen.peek(), both: s.both.peek() }])),
                layers: this.layers.peek().map(layer => ({
                    ...describeLayer(layer),
                    blob: layer.blob ? arrayBufferToBase64(layer.blob) : undefined,
                })),
            },

            visualMapping: this.visualMapping.peek(),
            debugDisplayOrientations: this.debugBoxes.peek(),
            showLeaves: this.showLeaves.peek(),
            showTerrain: this.showTerrain.peek(),
            showRoots: this.showRoots.peek(),
            showObstacles: this.showObstacles.peek(),
            showSeeds: this.showSeeds.peek(),
            performPicking: this.performPicking.peek(),

            plants: this.plants.peek(),
            //The measurement is a result, like plants: without it a reloaded session cannot show
            //the leaf area index mapping or re-export the numbers.
            obstacleLight: this.obstacleLight.peek(),
            obstacleLightMeta: this.obstacleLightMeta.peek(),
            obstacleLightSelection: this.obstacleLightSelection.peek(),
            obstacleMapping: this.obstacleMapping.peek(),
            historySize: this.historySize.peek(),
            //History is emitted separately, entry by entry - see below.
            simHoursPerTick: this.simHoursPerTick,

            fieldModelPath: this.fieldModelPath.peek(),
            fieldModelHash: this.fieldModelHash.peek(),
            fieldModelFrame: this.fieldModelFrame.peek(),
            fieldItemRegex: this.fieldItemRegex.peek(),
            fieldItemRegexMaterial: this.fieldItemRegexMaterial.peek(),
            fieldModelData: this.fieldModelData,
        };

        // Snapshot the index; bytes are streamed one frame at a time, already compressed when
        // the server or a local archive owns them.
        const history = this.history.slice();
        const savedMeasurement = this.archiveMeasurement;
        const fullMeasurement = savedMeasurement
            ? async () => savedMeasurement.stream()
            : runId && this.obstacleLightMeta.peek()?.dailySeriesOmitted ? async () => {
                const response = await fetch(`${location.protocol}//${BackendURI}/simulation/run/${runId}/obstaclelight/packed`);
                if (!response.ok || !response.body) throw new Error('The full measurement could not be saved.');
                return response.body;
            } : undefined;
        return { metadata: data, history, read: async e => {
            const local = localArchiveFrame(e);
            if (local) return local;
            if (e.s) return { bytes: e.s, plain: e.plain };
            if (!runId) throw new Error(`Frame ${e.t} has no stored source.`);
            const response = await fetch(`${location.protocol}//${BackendURI}/simulation/run/${runId}/frame/${e.t}/packed`);
            if (!response.ok) throw new Error(`Could not save frame ${e.t} (HTTP ${response.status}).`);
            return { bytes: new Uint8Array(await response.arrayBuffer()), plain: false };
        }, fullMeasurement, verify: runId ? async () => {
            const response = await fetch(`${location.protocol}//${BackendURI}/simulation/run/${runId}/index`);
            if (!response.ok || (response.headers?.get('X-Agro-Frame-Revision') ?? '0') !== revision)
                throw new Error('The run was resumed or became unavailable during saving. Please retry.');
        } : undefined };
    });

    /**
     * Writes the leaf area index and solar load measurement to a JSON file.
     *
     * Daily records and whole-period summaries at object, surface and band level, with a
     * definitions block so the file can be read without the source. See helpers/ObstacleLight.ts
     * for why the per-step series is deliberately absent.
     */
    exportObstacleLight = async () => {
        const light = this.obstacleLight.peek();
        if (!light || light.length === 0)
            return false;
        const meta = this.obstacleLightMeta.peek();
        const runId = this.runId.peek();

        //Where the complete measurement lives when this file cannot carry it. The server keeps it
        //for as long as it keeps the run, which is also why the URL is worth writing INTO the file:
        //a study opened months later can still say where the rest of its own data was.
        const fullSeriesUrl = meta?.dailySeriesOmitted && runId
            ? `${location.protocol}//${BackendURI}/simulation/run/${runId}/obstaclelight`
            : undefined;

        const document_ = buildObstacleLightExport(meta, light, this.obstacleLightSelection.peek(), fullSeriesUrl);
        downloadBlob(new Blob([JSON.stringify(document_, undefined, 1)], { type: 'application/json' }),
            '-leafareaindex', 'json');

        //And the detailed one alongside it, if the budget truncated this file.
        //
        //Two files rather than one merged document, deliberately. Merging means parsing a hundred
        //megabytes of JSON in the tab that has just finished a long run - the exact allocation the
        //budget exists to avoid - whereas this streams straight to disk and the browser never looks
        //inside it. The small file is the one a person opens; the large one is the one they load
        //into whatever actually does the analysis.
        if (this.archiveMeasurement) {
            downloadBlob(this.archiveMeasurement, '-leafareaindex-full', 'json.gz');
        } else if (fullSeriesUrl) {
            try {
                const res = await fetch(fullSeriesUrl);
                if (res.ok)
                    downloadBlob(await res.blob(), '-leafareaindex-full', 'json');
                else
                    console.warn(`The full leaf area index series is not on the server (HTTP ${res.status}). `
                        + `The summaries and the selection-wide series are complete in the file that was saved.`);
            } catch (err) {
                console.warn('Could not fetch the full leaf area index series:', err);
            }
        }
        return true;
    };

    load = async() => {
        const input = document.createElement("input");
        input.style.setProperty("display", "none");
        input.type = "file";
        input.accept = ".agro,.json,application/json,application/octet-stream";
        document.body.appendChild(input);
        const self = this;
        input.onchange = async e => {
            const target = e.target as HTMLInputElement;
            const file = target.files?.[0];
            if (!file) { input.remove(); return; }
            try {
                const archive = await readRunArchive(file);
                this.archiveMeasurement = archive?.fullMeasurement;
                const data = archive?.metadata ?? JSON.parse(await file.text());
                const seeds = self.seeds.peek();
                for(let i = seeds.length - 1; i >= 0; --i)
                    self.removeSeedAt(i);

                const obstacles = self.obstacles.peek();
                for(let i = obstacles.length - 1; i >= 0; --i)
                    self.removeObstacleAt(i);

                self.history = archive?.history ?? decodeSavedHistory(data.history);
                clearSceneCache();
                resetCompression();
                //A loaded session arrives entirely raw and would otherwise stay that way: the
                //compressor is normally driven by frames arriving from a run, and loading is the
                //other way a large history appears.
                scheduleCompression();
                self.simHoursPerTick = data.simHoursPerTick ?? 1;

                batch(() => {
                    self.hoursPerTick.value = data.hoursPerTick;
                    self.totalHours.value = data.totalHours;
                    self.fieldResolution.value = data.fieldResolution;
                    self.fieldSizeX.value = data.fieldSizeX;
                    self.fieldSizeZ.value = data.fieldSizeZ;
                    self.fieldSizeD.value = data.fieldSizeD;
                    self.terrainList = data.terrainList?.map((item, index) => item.hasOwnProperty('points') ? MeshTerrainItem.load(item, index) : BoxTerrainItem.load(item, index)) ?? [];
                    //Bumped, not restored. The saved number is a revision marker from another
                    //session, and a session saved and reloaded in the same tab can carry the value
                    //the signal already holds - which is no change, so the viewport keeps drawing
                    //the terrain the file was supposed to replace.
                    self.bumpTerrain();
                    self.initNumber.value = data.initNumber;
                    self.randomize.value = data.randomize;
                    self.renderMode.value = data.renderMode;
                    self.initialDate.value = data.initialDate ?? DEFAULT_INITIAL_DATE;
                    //Sessions saved before the site was a setting were all at the default one.
                    self.latitude.value = data.latitude ?? LATITUDE;
                    self.longitude.value = data.longitude ?? LONGITUDE;
                    self.altitude.value = data.altitude ?? ALTITUDE;
                    self.azimuthBase.value = data.azimuthBase ?? AZIMUTH;
                    self.azimuthOffset.value = data.azimuthOffset ?? 0;
                    self.siteTimeZone.value = data.siteTimeZone ?? undefined;
                    self.weather.value = Array.isArray(data.weather)
                        ? Float32Array.from(data.weather) : undefined;
                    //Sessions saved before the measurement existed carry none of these.
                    self.leafAreaIndexObstacles.value = data.leafAreaIndexObstacles ?? "";
                    self.leafAreaIndexSensors.value = data.leafAreaIndexSensors ?? 32768;
                    self.leafAreaIndexDepth.value = data.leafAreaIndexDepth ?? 3;
                    self.leafAreaIndexBandHeight.value = data.leafAreaIndexBandHeight ?? 0.5;
                    self.obstacleLight.value = data.obstacleLight;
                    self.obstacleLightMeta.value = data.obstacleLightMeta;
                    self.obstacleLightSelection.value = data.obstacleLightSelection;
                    self.obstacleMapping.value = data.obstacleMapping ?? ObstacleMappingOptions.None;
                    //Sessions saved before the ladder became independent switches carry a
                    //single number instead; translate rather than dropping their setting.
                    const lighting: LightingOptions = data.lighting
                        ?? (data.lightingTier !== undefined ? lightingFromLegacyTier(data.lightingTier) : LIGHTING_OFF);
                    self.lightDaylight.value = lighting.daylight ?? false;
                    self.lightShadows.value = lighting.shadows;
                    self.lightOcclusion.value = lighting.occlusion;
                    self.lightIndirect.value = lighting.indirect;
                    self.lightSecondBounce.value = lighting.secondBounce;
                    self.lightLeafTranslucency.value = lighting.leafTranslucency ?? false;
                    self.shadowBiasTexels.value = lighting.shadowBiasTexels ?? SHADOW_NORMAL_OFFSET_TEXELS;
                    //Sessions saved before the sky existed - including every legacy tier one -
                    //land on the default, which is off.
                    self.lightSky.value = data.lightSky ?? false;
                    self.viewportBackend.value = data.viewportBackend ?? "auto";
                    self.downloadRoots.value = data.downloadRoots;
                    self.exactPreview.value = data.exactPreview;

                    //Through the same adopter as a stored run, for the same reason: `load()` copies
                    //settings and no geometry, so a replaced species list draws every leaf and
                    //petal as the flat fallback quad until something re-fetches the outlines.
                    self.species.value = adoptSpeciesGeometry(
                        data.species.map(s => new Species().load(s)), self.species.peek());
                    self.behaviors.value = data.behaviors;

                    self.seedsPerField.value = data.seedsPerField;
                    self.seedsOptimalDistance.value = data.seedsOptimalDistance;
                    self.seeds.value = data.seeds.map(s => new Seed(s.species, s.px, s. py, s.pz, s.fi, false));

                    self.obstacles.value = data.obstacles.map(o => {
                        const obstacle = new Obstacle(o.type, o.px, o.py, o.pz, o.ax, o.ay, o.l, o.h, o.t, new Float32Array(o.vt), o.fc);
                        //Sessions saved before the group table existed simply have no mapping.
                        obstacle.groups = o.gr;
                        //A mesh in a session can only be the facade: layers are saved apart.
                        if (o.type === 'mesh') obstacle.category = ObstacleCategory.Facade;
                        return obstacle;
                    });
                    self.layers.value = [];
                    self.geoReference.value = undefined;

                    self.visualMapping.value = data.visualMapping;
                    self.debugBoxes.value = data.debugDisplayOrientations;
                    self.showLeaves.value = data.showLeaves;
                    self.showTerrain.value = data.showTerrain;
                    self.showRoots.value = data.showRoots;
                    self.showObstacles.value = data.showObstacles;
                    self.showSeeds.value = data.showSeeds;

                    self.performPicking.value = data.performPicking;

                    self.plants.value = data.plants;
                    //Measured, not read back - see measureHistoryBytes for why the recorded
                    //figure describes a different history than the one just loaded.
                    self.historySize.value = measureHistoryBytes(self.history);
                    self.historyCount.value = self.history.length;
                    //A loaded session has received nothing on the wire; every frame is simply held.
                    lastReceivedIndex = self.history.length - 1;
                    //A loaded session is not the run this tab may have just computed. Leaving the
                    //id in place points eviction and every re-fetch at a run that does not contain
                    //these frames: the payloads would be dropped as though the server held them,
                    //and fetching one back returns the SAME step of a DIFFERENT simulation, which
                    //decodes perfectly and is simply the wrong plants.
                    self.runId.value = '';
                    self.historyBudget.value = historyBudgetBytes(false);
                    self.evictedFrames.value = 0;
                    self.historyLimitHit.value = false;
                    try { sessionStorage.removeItem('agro.runId'); } catch { /* private mode */ }
                    //History was already rehydrated above, before this batch. It used to be
                    //assigned twice - harmless while it was a plain reference copy, but
                    //decodeSavedHistory consumes its source as it converts, so a second call
                    //saw entries it had already released and threw on `e.t`.
                    self.simHoursPerTick = data.simHoursPerTick;

                    self.fieldModelPath.value = data.fieldModelPath;
                    //The server is asked for the model when a run needs it.
                    self.fieldModelHash.value = data.fieldModelHash ?? '';
                    self.fieldModelFrame.value = readFrame(data.fieldModelFrame);
                    self.fieldModelMessage.value = '';
                    fieldModelConnection = null;
                    self.fieldItemRegex.value = data.fieldItemRegex;
                    self.fieldItemRegexMaterial.value = data.fieldItemRegexMaterial;
                    self.fieldModelData = data.fieldModelData;

                    showSceneAt(0);
                });

                self.play(PlayState.SeekBackward);

                //After the rest, and outside the batch: a layer whose blob the file does not
                //carry is fetched from the server by its hash.
                for (const [category, s] of Object.entries(data.environment?.categories ?? {}) as [string, any][]) {
                    const target = self.categorySwitches[Number(category) as ObstacleCategory];
                    if (!target) continue;
                    target.visible.value = s?.visible ?? true;
                    target.simulate.value = s?.simulate ?? target.simulate.peek();
                }
                const blobs = new Map<string, Uint8Array>();
                for (const layer of data.environment?.layers ?? [])
                    if (layer.hash && layer.blob) blobs.set(`${layer.hash}:${layer.kind ?? 'buildings'}`, base64ToArrayBuffer(layer.blob));
                await self.restoreEnvironment(data.environment?.geoReference, data.environment?.layers, blobs, data.environment?.sources);

                input.remove();
            } catch (error) {
                console.error('Could not load simulation:', error);
                alert(error instanceof Error ? error.message : String(error));
            } finally { input.remove(); }
        };
        input.click();
    }

    gltf = () => {
        //The scene graph lives in the renderer now, so it does the export. Backends that
        //cannot export simply do not implement the optional method.
        const renderer = activeRenderer.current;
        if (renderer?.exportGLTF)
            renderer.exportGLTF(json => this.saveTextFile(json, 'gltf'));
        else
            console.warn('The active viewport does not support glTF export.');
    }

    prim = async () => {
        const i = Math.min(this.playPointer.peek(), st.history.length - 1);
        if (i < 0) return;
        const e = this.history[i];
        this.saveBinaryFile(await rawFrameBytes(e), `_${e.t}`, 'prim');
    }

    uploadFieldModel = async (f: File) => {
        //An explicit upload is the more recent intent, so it replaces whatever stored run was
        //going to supply the terrain. Leaving it set would send the server looking for a model
        //that the user has just decided against.
        this.fieldModelRunId.value = '';
        this.fieldModelData = await Parse(f);
        // const bytes = new Uint8Array(await f.arrayBuffer());
        // this.fieldModelData = bytes;
        this.fieldModelPath.value = f.name;
        if (hubConnection.state !== SignalR.HubConnectionState.Connected)
            await start();

        if (hubConnection.state == SignalR.HubConnectionState.Connected)
        {
            const where = this.facadeWhere();
            const res = await fetch(`${location.protocol}//${BackendURI}/simulation/terrain?name=${encodeURIComponent(f.name)}${where ? `&where=${encodeURIComponent(JSON.stringify(where))}` : ''}`, {
                body: this.fieldModelData,
                method: 'post',
                headers: {
                    Accept: 'application/json',
                    'Content-Type': 'text/plain'
                }
            });
            if (!res.ok) { this.fieldModelMessage.value = await refusal(res, 'facade import'); return; }
            await this.forgetAlignment();
            await this.showFieldModel(await res.json());
            void this.refreshDatasets();
        }
    }

    /**
     * Loads a facade model the server already has.
     *
     * Returns what went wrong, if anything did.
     */
    openFieldModel = async (hash: string, name: string, frame?: FieldModelFrame): Promise<string | undefined> => {
        const problem = await this.readFieldModel(frame ? { Frame: frame } : { Where: this.facadeWhere() }, hash);
        if (problem) return problem;
        this.fieldModelRunId.value = '';
        this.fieldModelData = undefined;
        this.fieldModelPath.value = name;
        if (!frame) await this.forgetAlignment();
        return undefined;
    }

    /** Asks the server to read a stored model, and shows it when that changed anything. */
    private readFieldModel = async (request: object, hash = this.fieldModelHash.peek()): Promise<string | undefined> => {
        if (!hash) return 'Load the facade model again: the server does not have it.';
        const res = await fetch(`${location.protocol}//${BackendURI}/simulation/terrain/${hash}`,
            { method: 'post', body: JSON.stringify(request), headers: { 'Content-Type': 'application/json' } });
        if (!res.ok) return refusal(res, 'facade import');
        await this.showFieldModel(await res.json());
        return undefined;
    }

    /** Takes over a model as the server read it. The seeds of the model that is already loaded go with it. */
    private showFieldModel = async (json: any) => {
        const reading: FieldModelReading = { ...json, frame: readFrame(json.frame) };
        const same = reading.hash !== null && reading.hash === this.fieldModelHash.peek();
        const previous = this.fieldModelFrame.peek();
        if (reading.id) {
            if (hubConnection.state !== SignalR.HubConnectionState.Connected) await start();
            //The new trays arrive before this returns: the server sends them inside the call.
            await hubConnection.invoke("terrain", reading.id, this.hoursPerTick.peek(), this.fieldItemRegex.peek(), this.fieldItemRegexMaterial.peek(), this.fieldResolution.peek());
            fieldModelConnection = hubConnection.connectionId;
        }
        batch(() => {
            this.fieldModelHash.value = reading.hash ?? '';
            this.fieldModelFrame.value = reading.frame;
            if (reading.message) this.fieldModelMessage.value = reading.message;
            if (same) for (const seed of this.seeds.peek()) seed.follow(previous, reading.frame);
            this.needsRender.value = true;
        });
    }

    /** Another model has its own place. */
    forgetAlignment = async () => {
        this.facadeAlignment.value = undefined;
        this.facadeAlignStatus.value = '';
        this.setFacadeBox(undefined);
        await this.cutFacadeOut();
    }

    /**
     * Makes sure the server simulates the facade this tab is showing.
     *
     * The server keeps a model per connection. After a reload, a dropped connection or a loaded
     * session it has none, and the run would grow the plants on a plain field.
     */
    private ensureFieldModel = async () => {
        const hash = this.fieldModelHash.peek();
        if (!hash || this.fieldModelRunId.peek() || fieldModelConnection === hubConnection.connectionId) return;
        const problem = await this.readFieldModel({ Frame: this.fieldModelFrame.peek() }, hash);
        if (problem) throw new Error(problem);
    }

    clearFieldModel = () => {
        this.fieldModelData = undefined;
        this.fieldModelPath.value = "";
        this.fieldModelRunId.value = '';
        this.fieldModelHash.value = '';
        this.fieldModelFrame.value = DEFAULT_FRAME;
        this.fieldModelMessage.value = '';
    }


    uploadSeedsDistribution = async (f: File) => {
        const text = await f.text();
        const data = JSON.parse(text) as ITrayModel[];

        this.clearSeeds();

        const speciesMap = new Map<string, Species>();
        const normalize = (s: string) => {
            return s?.toLowerCase()
                    .normalize('NFD') // Decomposes accented characters
                    .replace(/[\u0300-\u036f]/g, '') // Removes diacritics
                    .replace(/[^a-zA-Z0-9\s]/g, '') // Removes special characters
                    .replace(/\s{1,}/g, ' ') //Remove multiple spaecs
                    .trim();
        };
        this.species.value.forEach(x => {
            if (x.name.value?.length > 0)
                speciesMap.set(normalize(x.name.value), x);
            if (x.aka.value?.length > 0)
                speciesMap.set(normalize(x.aka.value), x);
        });

        const speciesWordsMap : {words: string[], key: string}[] = [];
        Array.from(speciesMap.keys()).forEach(key => {
            speciesWordsMap.push({words: key.split(" "), key});
        });

        function bestSpeciesWordMatch(input: string)
        {
            const needle = input.split(" ");
            let bestValue = -1;
            let bestKey;
            speciesWordsMap.forEach(item => {
                let i = 0;
                for(; i < needle.length && i < item.words.length && needle[i] === item.words[i]; ++i) { }
                if (i > bestValue)
                {
                    bestValue = i;
                    bestKey = item.key;
                }
            });

            if (bestKey)
            {
                const result = speciesMap.get(bestKey);
                if (result) speciesMap.set(input, result);
                return result;
            }
            return undefined;
        }

        const result : Seed[] = [];
        data.forEach(section => {
            section.plants.forEach(seed => {
                const options : string[] = [];
                if (seed.species)
                    options.push(normalize(seed.species));
                if (seed.speciesName)
                    options.push(normalize(seed.speciesName));
                if (seed.botanicalName)
                    options.push(normalize(seed.botanicalName));

                let species : Species | undefined;

                for(let i = 0; i < options.length; ++i)
                    if (!species) species = speciesMap.get(options[i]);

                if (!species)
                {
                    for(let i = 0; i < options.length; ++i)
                        if (!species)
                            species = bestSpeciesWordMatch(options[i]);
                }

                if (species)
                {
                    const sectionIndex = this.terrainList.findIndex(x => x.id == section.sectionId);
                    if (sectionIndex >= 0)
                    {
                        //in the coordinates of the facade model, so read like the model
                        const { x, y, z } = seed;
                        const p = fromFile({ x, y, z }, this.fieldModelFrame.peek());
                        const planted = new Seed(species.name.peek(), p.x, p.y, p.z, sectionIndex, true);
                        planted.filePosition = { x, y, z };
                        result.push(planted);
                    }
                }
            });
        });
        this.seeds.value = [ ...result]

        // this.seedsDistributionData = await f.text();
        // this.seedsDistributionPath.value = f.name;
        // if (hubConnection.state !== SignalR.HubConnectionState.Connected)
        //     await start();

        // if (hubConnection.state == SignalR.HubConnectionState.Connected)
        // {
        //     const bufferResponse = await fetch(`${location.protocol}//${BackendURI}/simulation/seeds`, {
        //         body: this.seedsDistributionData,
        //         method: 'post',
        //         headers: {
        //             'Accept': 'application/json',
        //             'Content-Type': 'application/json'
        //         }
        //     });
        //     const distributionId = await bufferResponse.text();
        //     hubConnection.invoke("seeds", distributionId);
        // }
    }

    clearSeedsDistribution = () => {
        this.seedsDistributionData = undefined;
        this.seedsDistributionPath.value = "";
    }

    speciesLinksCount(species: string) {
        return this.seeds.value.reduce((a, c) => a + (c.species.value == species ? 1 : 0), 0)
    }

    //--- the archive of stored runs -------------------------------------------------------
    //
    //A run outlives the tab that started it: the server keeps its frames, its request, its soil
    //and its measurement. What was missing was any way back to one. These five methods are that
    //way - list them, open one, delete one, and start a new run from one either unchanged
    //(continue) or as a starting point to edit (fork).
    //
    //Neither continue nor fork RESUMES anything, and the wording in the panel says so. Nothing in
    //this project serializes live world state, so a child run is computed again from its parent's
    //recorded request. For a deterministic parent that reproduces it exactly and the comparison
    //means something; for any other it is a second sample of the same scenario.

    refreshRuns = async () => {
        this.runsLoading.value = true;
        try {
            const res = await fetch(`${location.protocol}//${BackendURI}/simulation/runs?limit=${RUNS_PAGE_LIMIT}`);
            if (!res.ok) throw new Error(`HTTP ${res.status}`);
            const listing = await res.json() as IStoredRun[];
            batch(() => {
                this.runs.value = listing;
                this.runsError.value = '';
            });
        } catch (err) {
            this.runsError.value = `Could not list the stored runs: ${err}`;
            console.warn('Could not list the stored runs:', err);
        } finally {
            this.runsLoading.value = false;
        }
    }

    /**
     * Opens a stored run for viewing: its soil, its scenario and its whole timeline.
     *
     * The fetches are not interchangeable in order. Seeds are positioned against `terrainList` -
     * `new Seed` reads the tray it belongs to - so the terrain has to be in place before the
     * request is applied, and the timeline comes last because showing a frame needs both.
     *
     * Everything this tab was holding goes first, deliberately. A stored run is a different
     * simulation from whatever was on screen, and keeping the old history would leave frames in
     * the timeline that the new run id cannot serve: re-fetching one returns the same step of a
     * DIFFERENT simulation, which decodes perfectly and is simply the wrong plants.
     */
    loadStoredRun = (runId: string): Promise<boolean> => this.openStoredRun(runId, false);

    /**
     * The shared body of View and Fork.
     *
     * They differ in one thing: View is about the frames and is pointless without them, while a
     * Fork wants the SCENARIO - which survives even when the frames do not. A run stopped before
     * its first step has a complete request.json and an empty frames directory, and its settings
     * are as forkable as any other run's.
     */
    private openStoredRun = async (runId: string, allowEmpty: boolean): Promise<boolean> => {
        if (this.computing.peek()) {
            this.runsError.value = 'A simulation is running in this tab. Stop it before opening a stored run.';
            return false;
        }
        //One at a time, globally and not per row. Two opens in flight interleave their terrain,
        //scenario and timeline writes into one tab, and the result is a scene assembled from two
        //different simulations with nothing to say which parts came from where.
        if (this.runsBusy.peek()) {
            this.runsError.value = 'Still opening the previous run.';
            return false;
        }
        this.runsBusy.value = runId;
        try {
            const meta = await fetchStoredRun(runId);
            if (!meta) {
                this.runsError.value = `Run ${runId} is no longer on the server.`;
                await this.refreshRuns();
                return false;
            }
            //Checked BEFORE anything is torn down. A run can genuinely hold no frames - one that
            //was stopped before its first step, which every store accumulates - and finding that
            //out after clearing the timeline costs the user the scene they were looking at in
            //exchange for an error message.
            const hasFrames = meta.storedFrames > 0;
            if (!hasFrames && !allowEmpty) {
                this.runsError.value = `Run ${runId} stored no frames; there is nothing to show.`;
                return false;
            }

            batch(() => {
                this.playing.value = PlayState.None;
                this.playPointer.value = 0;
                //The scene, not only the timeline. `syncTimelineToIndex` redraws only when the
                //pointer MOVES, so a run with a single stored frame lands on pointer 0 - where the
                //pointer already was - and leaves the previous run's plants on screen under this
                //run's name.
                this.scene.value = [];
                this.historySize.value = 0;
                this.historyCount.value = 0;
                this.historyLimitHit.value = false;
                this.evictedFrames.value = 0;
                this.renderer.value = '';
                this.simLength.value = 0;
                this.simStep.value = 0;
                //A stored run carries no measurement on the wire. Leaving the previous one would
                //colour these obstacles by numbers belonging to a scene that is no longer shown.
                this.obstacleLight.value = undefined;
                this.obstacleLightMeta.value = undefined;
                this.obstacleLightSelection.value = undefined;
                this.plants.value = [];
            });
            this.history.length = 0;
            this.archiveMeasurement = undefined;
            clearSceneCache();
            resetCompression();

            //Whatever fork was being set up, this run supersedes it. Carrying the old values over
            //would file the next simulation as a child of a run nobody is looking at any more, and
            //build it on a facade belonging to a third one. Fork and Continue set them again
            //immediately afterwards, for the run the user actually picked.
            batch(() => {
                this.lineageParentRunId.value = '';
                this.fieldModelRunId.value = '';
            });

            //The soil as the socket delivered it when the model was uploaded. A run stored before
            //terrains were kept simply has none, and draws its plants over the default field -
            //which is why the panel says whether a run has one before offering to open it.
            await this.restoreStoredTerrain(runId, meta.hasTerrain, meta.fieldModelName);
            this.adoptStoredModel(meta);
            await this.restoreStoredScenario(runId);

            this.runsError.value = '';
            //A run with no frames leaves the tab pointed at nothing. Deliberate: `runId` is what
            //makes dropping a payload from memory safe, and an id that serves no frames turns that
            //promise into a lie the moment a new run fills the history.
            if (!hasFrames) {
                console.log(`Loaded the scenario of run ${runId}; it stored no frames.`);
                return true;
            }

            batch(() => {
                this.runId.value = runId;
                this.viewingRunId.value = runId;
                //The clock multiplies a frame's step by this; without it the run is drawn on the
                //wrong timeline and nothing else on the page could tell.
                this.simHoursPerTick = meta.hoursPerTick;
            });
            refreshHistoryBudget();
            //Reattaching this tab to a run it did not start is what makes the id survive a reload.
            try { sessionStorage.setItem('agro.runId', runId); } catch { /* private mode */ }

            const frames = await syncTimelineToIndex(runId, true);
            if (frames === 0) {
                this.runsError.value = `Run ${runId} has no stored frames to show.`;
                return false;
            }
            console.log(`Opened stored run ${runId}: ${frames} frames, ${meta.plants} plants.`);
            return true;
        } catch (err) {
            this.runsError.value = `Could not open run ${runId}: ${err}`;
            console.warn(`Could not open run ${runId}:`, err);
            return false;
        } finally {
            this.runsBusy.value = '';
        }
    }

    /**
     * Rebuilds the trays and the imported obstacles of a stored run.
     *
     * The same bytes and the same decoder as the socket's `terrain` message - this is that message
     * fetched over REST instead of pushed. Mesh obstacles are replaced rather than appended, for
     * the same reason the socket handler replaces them: they belong to the model, not to the user.
     */
    restoreStoredTerrain = async (runId: string, available: boolean, modelName?: string | null) => {
        if (available) {
            try {
                const res = await fetch(`${location.protocol}//${BackendURI}/simulation/run/${runId}/terrain`);
                if (!res.ok) throw new Error(`HTTP ${res.status}`);
                const reader = new BinaryReader(new Uint8Array(await res.arrayBuffer()));
                const result = reader.readTerrain();
                this.terrainList = result.terrains;
                this.obstacles.value = [...this.obstacles.peek().filter(x => x.category !== ObstacleCategory.Facade), ...result.obstacles];
                this.bumpTerrain();
                return;
            } catch (err) {
                console.warn(`Could not read the terrain of run ${runId}:`, err);
            }
        }

        //Nothing stored, or it could not be read. Keep what this tab is already showing when it
        //came from the SAME model file the run names - a user who has just uploaded that facade,
        //or who opened a sibling run built on it, is looking at the right trays already, and
        //throwing them away to show nothing is the worse of the two wrong answers. `fieldModelPath`
        //still holds the previous scenario's model here; the new one is applied afterwards.
        const loaded = this.fieldModelPath.peek();
        if (modelName && loaded && modelName === loaded && this.terrainList.length > 0) {
            console.log(`Run ${runId} has no stored terrain; keeping the loaded '${loaded}', which is the model it names.`);
            return;
        }

        //Otherwise clear, rather than draw this run's plants inside somebody else's trays.
        this.terrainList = [];
        this.obstacles.value = this.obstacles.peek().filter(x => x.category !== ObstacleCategory.Facade);
        this.bumpTerrain();
    }

    /** The facade model behind a stored run, so that this tab can align it, resize it or run it again. */
    adoptStoredModel(run: IStoredRun) {
        batch(() => {
            this.fieldModelHash.value = run.hasFieldModel ? run.fieldModelHash ?? '' : '';
            this.fieldModelFrame.value = readFrame(run.fieldModelFrame);
            this.fieldModelMessage.value = '';
        });
        fieldModelConnection = null;
    }

    /**
     * Marks the terrain dirty for the viewport.
     *
     * `terrainList` is a plain array, so nothing reacts to it: `terrainTimestamp` is the only thing
     * the renderer subscribes to. A counter rather than `Date.now()`, which it used to be - two
     * terrain loads inside one millisecond wrote the same value, the signal saw no change, and the
     * trays sat in appstate while the screen kept the previous scene.
     */
    bumpTerrain() {
        this.terrainTimestamp.value = this.terrainTimestamp.peek() + 1;
    }

    /**
     * Puts a stored run's scenario back into the editor.
     *
     * The stored request is the SERVER's shape, not the session file's: PascalCase, angles in
     * radians, and short keys inside `Plants` and `Obstacles` (`S`/`P`/`F`, `T`/`H`/`D`/`O`/`L`).
     * That is what makes this its own function rather than a call to `load()` - the two formats
     * describe the same scenario and share not one key.
     */
    restoreStoredScenario = async (runId: string) => {
        //Ordered against the startup fetch rather than racing it - see `speciesReady`.
        await speciesReady;
        const res = await fetch(`${location.protocol}//${BackendURI}/simulation/run/${runId}/request`);
        if (!res.ok) throw new Error(`the stored request is missing (HTTP ${res.status})`);
        const response = await res.json();

        //Replaced wholesale rather than removed one at a time. `removeSeedAt` copies the whole
        //array and writes the signal for EACH removal, so clearing a 4,134-plant stand that way is
        //four thousand array copies and four thousand re-renders before the first new seed exists -
        //on precisely the runs this panel is for. The assignments below replace both lists anyway.
        //The facade only: environment layers are rebuilt below from what the request names.
        const meshObstacles = this.obstacles.peek().filter(x => x.category === ObstacleCategory.Facade);

        batch(() => {
            this.hoursPerTick.value = response.HoursPerTick ?? 1;
            this.totalHours.value = response.TotalHours ?? 744;
            this.fieldResolution.value = response.FieldResolution ?? 0.5;
            if (response.FieldSize) {
                this.fieldSizeX.value = response.FieldSize.X;
                this.fieldSizeD.value = response.FieldSize.D;
                this.fieldSizeZ.value = response.FieldSize.Z;
            }
            //`randomize` off, because the stored seed is the point: a run reopened to be forked
            //should start from the number that produced it, not from a fresh random one.
            this.initNumber.value = Number(response.Seed ?? 42);
            this.randomize.value = false;
            //A CALENDAR DAY, not an instant. The request stores a C# DateTime, so this arrives as
            //"2026-02-01T00:00:00", while everything downstream treats initialDate as YYYY-MM-DD:
            //`<input type="date">` blanks anything else, `localMidnightToUtc` does
            //`split('-').map(Number)` and gets NaN for the day, and `new Date(`${date}T11:00:00Z`)`
            //becomes an Invalid Date - which propagates as a NaN sun altitude that never trips the
            //`altitude <= 0` night check, so the shadow map is pointed in a direction made of NaN.
            this.initialDate.value = response.InitialDate
                ? String(response.InitialDate).slice(0, 10) : DEFAULT_INITIAL_DATE;
            //Defaults matched to Agro/AgroWorld.cs, so importing a request written before the
            //site was settable reproduces the run it describes rather than the current form.
            this.latitude.value = response.Latitude ?? LATITUDE;
            this.longitude.value = response.Longitude ?? LONGITUDE;
            this.altitude.value = response.Altitude ?? ALTITUDE;
            this.azimuthBase.value = response.AzimuthBase ?? AZIMUTH;
            this.azimuthOffset.value = response.AzimuthOffset ?? 0;
            this.renderMode.value = response.RenderMode ?? 0;
            if (response.SamplesPerPixel) this.samplesPerPixel.value = response.SamplesPerPixel;
            this.deterministic.value = response.Deterministic ?? false;
            this.contactEngine.value = response.ContactEngine ?? 0;
            this.exactPreview.value = response.ExactPreview ?? false;
            this.downloadRoots.value = response.DownloadRoots ?? false;

            this.leafAreaIndexObstacles.value = response.LeafAreaIndexObstacles ?? '';
            this.leafAreaIndexSensors.value = response.LeafAreaIndexSensors ?? 32768;
            this.leafAreaIndexDepth.value = response.LeafAreaIndexDepth ?? 3;
            this.leafAreaIndexBandHeight.value = response.LeafAreaIndexBandHeight ?? 0.5;

            this.fieldModelPath.value = response.FieldModelPath ?? '';
            this.fieldItemRegex.value = response.FieldItemRegex ?? 'erde';
            this.fieldItemRegexMaterial.value = response.FieldItemRegexMaterial ?? false;
            //The OBJ itself is on the SERVER, not here. Nothing in this tab can re-upload it, and
            //nothing needs to: a run started from here names the stored run instead.
            this.fieldModelData = undefined;

            if (Array.isArray(response.Species) && response.Species.length > 0)
                this.species.value = adoptSpeciesGeometry(
                    response.Species.map((x: any) => new Species().load(camelizeTopLevel(x))),
                    this.species.peek());

            //Unconditional, so a run with no seeds clears the previous scenario's rather than
            //inheriting them - the panel would then show plants this run never had.
            this.seeds.value = Array.isArray(response.Plants)
                ? response.Plants.map((p: any) =>
                    new Seed(p.S ?? '', p.P?.X ?? 0, p.P?.Y ?? 0, p.P?.Z ?? 0, p.F ?? 0, false))
                : [];

            //Only the primitives are rebuilt here. An imported model's obstacles travel as ONE
            //'mesh' placeholder in the request and as real geometry in the terrain, which has
            //already been applied - rebuilding the placeholder would add an empty mesh on top of
            //the real one.
            this.obstacles.value = [
                ...meshObstacles,
                ...(Array.isArray(response.Obstacles) ? response.Obstacles : [])
                    .filter((o: any) => o.T === 'wall' || o.T === 'umbrella')
                    .map((o: any) => new Obstacle(o.T, o.P?.X ?? 0, o.P?.Y ?? 0, o.P?.Z ?? 0,
                        0, o.O ?? 0, (o.T === 'umbrella' ? o.R : o.L) ?? 0, o.H ?? 0, o.D ?? 0,
                        new Float32Array(0), [])),
            ];
        });

        //The zone the server derived from these coordinates, and the weather the run ran under.
        //Neither is in the request: the zone comes from a coordinate lookup the browser has no
        //equivalent for, and the weather is planned from the seed. Without them a reopened run at
        //a moved site keeps the DEFAULT zone - shifting every sun position and the whole sky by
        //the offset, while still looking entirely plausible - and previews a clear sky over steps
        //the simulation ran under cloud.
        await this.restoreStoredSite(runId);
        await this.restoreEnvironment(response.GeoReference, response.Environment);
        this.needsRender.value = true;
    }

    /**
     * The site and the weather of a stored run, recomputed server-side from its own request.
     *
     * Failure is warned about and swallowed rather than rethrown: the scenario is already
     * restored and the run is perfectly openable. What is lost is the sky's fidelity, and both
     * fallbacks - the default zone and a clear sky - are documented behaviour, not an error.
     */
    private restoreStoredSite = async (runId: string) => {
        try {
            const res = await fetch(`${location.protocol}//${BackendURI}/simulation/run/${runId}/site`);
            if (!res.ok) return;
            const site = await res.json();
            batch(() => {
                this.latitude.value = site.latitude ?? this.latitude.peek();
                this.longitude.value = site.longitude ?? this.longitude.peek();
                this.altitude.value = site.altitude ?? this.altitude.peek();
                this.azimuthBase.value = site.azimuthBase ?? this.azimuthBase.peek();
                this.azimuthOffset.value = site.azimuthOffset ?? this.azimuthOffset.peek();
                this.siteTimeZone.value = site.timeZone || undefined;
                this.weather.value = decodeSkyCoverage(site.skyCoverage);
            });
        } catch (err) {
            console.warn(`Could not restore the site of run ${runId}:`, err);
        }
    };

    /**
     * Deletes a stored run, after asking.
     *
     * The only way a user gets bytes back on their own terms - eviction is oldest-first and knows
     * nothing about which run mattered. Irreversible and often tens of gigabytes, hence the
     * confirmation, and hence quoting the size in it.
     */
    deleteStoredRun = async (run: IStoredRun): Promise<boolean> => {
        if (this.runsBusy.peek()) {
            this.runsError.value = 'Another run is being opened; try again in a moment.';
            return false;
        }
        this.runsBusy.value = run.id;
        try {
            const res = await fetch(`${location.protocol}//${BackendURI}/simulation/run/${run.id}`, { method: 'DELETE' });
            const body = await res.json().catch(() => ({ deleted: res.ok, reason: `HTTP ${res.status}` }));
            if (!body.deleted) {
                this.runsError.value = body.reason || `Could not delete run ${run.id}.`;
                return false;
            }
            //This tab was showing the run that has just gone. Clearing the id is not enough: the
            //timeline it left behind is mostly entries whose payloads live on the server, so
            //scrubbing onto one would fetch a run that no longer exists and quietly draw nothing.
            //Better an empty viewport than a timeline that lies about what it can show.
            if (this.runId.peek() === run.id) {
                this.history.length = 0;
            this.archiveMeasurement = undefined;
                clearSceneCache();
                resetCompression();
                batch(() => {
                    this.viewingRunId.value = '';
                    this.historyCount.value = 0;
                    this.historySize.value = 0;
                    this.evictedFrames.value = 0;
                    this.playPointer.value = 0;
                    this.playing.value = PlayState.None;
                    this.scene.value = [];
                    this.plants.value = [];
                });
                //Drops the id, restores the no-server memory budget and forgets the reload hint.
                forgetRun();
            }
            if (this.lineageParentRunId.peek() === run.id) this.lineageParentRunId.value = '';
            if (this.fieldModelRunId.peek() === run.id) this.fieldModelRunId.value = '';
            this.runsError.value = '';
            await this.refreshRuns();
            return true;
        } catch (err) {
            this.runsError.value = `Could not delete run ${run.id}: ${err}`;
            return false;
        } finally {
            this.runsBusy.value = '';
        }
    }

    /**
     * Loads a stored run's scenario into the editor as the starting point for a new one.
     *
     * Stops there on purpose: a fork exists to be CHANGED, so it opens the run, records where the
     * new run will come from, and leaves the user on the simulation tab with everything editable.
     * Pressing Simulate is the fork.
     */
    forkStoredRun = async (run: IStoredRun): Promise<boolean> => {
        //`allowEmpty`, because a fork wants the settings and a run that stored no frames still has
        //all of them.
        if (!await this.openStoredRun(run.id, true)) return false;
        batch(() => {
            this.lineageParentRunId.value = run.id;
            //Only when the model is actually still there. Pointing at a run whose model has been
            //collected would have the server silently fall back to a flat default field.
            this.fieldModelRunId.value = run.hasFieldModel ? run.id : '';
            this.activeTab.value = 'tab-sim';
        });
        return true;
    }

    /**
     * Carries an incomplete run on from where it stopped, without recomputing a step of it.
     *
     * The real thing, as opposed to `continueStoredRun`: the server restores the world from the
     * checkpoint it wrote and the loop picks up at that step, so a run stopped at simulated month
     * four resumes at month four rather than spending the compute again to get back there. The same
     * path extends a FINISHED run past the horizon it was given, because a completed run writes a
     * checkpoint too.
     *
     * Everything but the total comes from the run itself. A world grown under one set of parameters
     * cannot be handed different ones half way through and still be one experiment.
     */
    resumeStoredRun = async (run: IStoredRun, extraHours: number): Promise<boolean> => {
        if (this.computing.peek()) {
            this.runsError.value = 'A simulation is running in this tab. Stop it before resuming another.';
            return false;
        }
        if (!run.hasCheckpoint) {
            this.runsError.value = `Run ${run.id} has no checkpoint, so it cannot be resumed. Fork it to recompute it instead.`;
            return false;
        }
        //Opened first, so the tab is showing the run it is about to extend - and so its timeline,
        //trays and scenario are the ones the new frames will append to.
        if (!await this.openStoredRun(run.id, true)) return false;

        const total = Math.max(1, (run.totalHours || this.totalHours.peek()) + Math.max(0, extraHours));
        batch(() => {
            this.totalHours.value = total;
            this.computing.value = true;
            this.playing.value = PlayState.ForwardWaiting;
            this.simLength.value = 0;
            this.lineageParentRunId.value = '';
            this.fieldModelRunId.value = '';
        });

        if (hubConnection.state !== SignalR.HubConnectionState.Connected) await start();
        if (hubConnection.state !== SignalR.HubConnectionState.Connected) {
            this.computing.value = false;
            this.runsError.value = 'Not connected to the server.';
            return false;
        }

        //Through the same upload-then-start path a normal run takes; only ResumeRunId differs, and
        //the server reads the scenario from the run rather than from this body.
        const body = { ...this.requestBodyForResume(), TotalHours: Math.trunc(total), ResumeRunId: run.id };
        try {
            const prepared = await fetch(`${location.protocol}//${BackendURI}/simulation/upload`, {
                body: JSON.stringify(body), method: 'post',
                headers: { Accept: 'application/json', 'Content-Type': 'application/json' },
            });
            const preparedID = await prepared.text();
            if (!(preparedID?.length > 0)) throw new Error('the server did not accept the request');
            await hubConnection.invoke('start', preparedID);
            this.previewRequest.value = true;
            this.runsError.value = '';
            return true;
        } catch (err) {
            batch(() => { this.computing.value = false; this.renderer.value = 'error'; });
            //The server refuses a resume it cannot honour - no checkpoint, a checkpoint that does
            //not fit, or a total the run has already passed - and says which.
            this.runsError.value = `Could not resume run ${run.id}: ${(err as any)?.message ?? err}`;
            return false;
        }
    }

    /** The request body a resume sends. Only TotalHours and ResumeRunId are read by the server. */
    private requestBodyForResume = () => ({
        HoursPerTick: Math.trunc(this.hoursPerTick.peek()),
        TotalHours: Math.trunc(this.totalHours.peek()),
        RequestGeometry: true,
    });

    /**
     * Starts a new run that carries a stored one further in simulated time.
     *
     * It is a RE-RUN, not a resume, and the panel says so: the world is rebuilt from the recorded
     * request and computed from step zero to the new total. There is no checkpoint of live world
     * state to start from - the store holds exported geometry, which is a picture of the plants
     * and not the plants. For a deterministic parent the first stretch reproduces it exactly, so
     * the extension is genuinely a continuation; otherwise it is a fresh sample of the scenario.
     */
    continueStoredRun = async (run: IStoredRun, extraHours: number): Promise<boolean> => {
        if (!await this.openStoredRun(run.id, true)) return false;
        batch(() => {
            this.totalHours.value = Math.max(1, (run.totalHours || this.totalHours.peek()) + Math.max(0, extraHours));
            this.lineageParentRunId.value = run.id;
            this.fieldModelRunId.value = run.hasFieldModel ? run.id : '';
            this.activeTab.value = 'tab-home';
        });
        await this.run();
        return true;
    }

    private saveTextFile(data: string, ext: string) {
        downloadText(data, ext);
    }

    private saveBinaryFile(data: Uint8Array, frame: string, ext: string) {
        //The cast is the generic-Uint8Array/BlobPart variance in newer lib.dom typings, not a
        //real mismatch - Blob accepts any ArrayBufferView. Copying to satisfy it would duplicate
        //a 60 MB frame for nothing.
        downloadBinary(data as unknown as BlobPart, ext, frame);
    }
}

const st = new State();
/**
 * The cloud cover to preview a timestep under.
 *
 * A free function taking the series rather than a method reading the signal, so a caller in a
 * reactive effect can read `weather.value` itself and pass it in - a bare read for its
 * subscription alone is deleted by terser, which is how a signal subscription silently dies in
 * production only.
 *
 * No series means a CLEAR sky. The preview then shows the clear-sky dome for the instant, which
 * differs from the simulation's on an overcast step; that is an honest limitation of an older
 * run, not a failure.
 */
export function skyCoverageAt(series: Float32Array | undefined, timestep: number): number {
    if (!series || series.length === 0) return 0;
    const i = timestep < 0 ? 0 : timestep >= series.length ? series.length - 1 : timestep;
    const v = series[i];
    return v > 0 ? (v < 1 ? v : 1) : 0;
}

export default st;
//A run this tab started may still be computing, or may have finished while the page was away.
void resumeWork();

if (typeof window !== 'undefined')
    window.addEventListener('keydown', e => {
        if (e.key === 'Escape')
            for (const layer of st.layers.peek()) layer.setSelected(-1);
    });
//now that the singleton is exported push in the default seed
st.seeds.value = [ new Seed(st.species.peek()[0].name.peek(), st.fieldSizeX.peek() * 0.5, -0.01, st.fieldSizeZ.peek() * 0.5, 0, false) ];
speciesReady = fetch(`${location.protocol}//${BackendURI}/Simulation/species`, { headers: { Accept: 'application/json', 'Content-Type': 'application/json' }}).then(response => response.json()).then((list: Species[]) => {
    const species = list.map(x => new Species().load(x));
    //One place fetches leaf and petal outlines, so that replacing the species list - which opening
    //a stored run and loading a session both do - cannot quietly skip it.
    void fetchSpeciesGeometry(species);
    st.species.value = species;
});

fetch(`${location.protocol}//${BackendURI}/Simulation/behaviors`, { headers: { Accept: 'application/json', 'Content-Type': 'application/json' }}).then(response => response.json()).then((list: string[]) => st.behaviors.value = list);

effect(() => {
    //Depending on hubConnected is what lets a request survive being made too early: the
    //effect re-runs when the socket comes up and flushes it. The short-circuit is safe here
    //only because the second read happens whenever the first is true, which is the only case
    //that does anything.
    if (st.previewRequest.value && hubConnected.value) {
        //The hub can drop between the state check and the call, and an unhandled rejection
        //would take out the effect. Re-arm only if the connection actually went away: that
        //case is picked up again when hubConnected flips back, whereas re-arming on a
        //server-side failure while still connected would spin the effect.
        hubConnection.invoke("preview").catch(e => {
            console.warn("preview request failed", e);
            if (hubConnection.state !== SignalR.HubConnectionState.Connected)
                st.previewRequest.value = true;
        });
        st.previewRequest.value = false;
    }
});

effect(() => {
    st.playRequest.value = st.playing.value != PlayState.None;
});

effect(() => {
    if (st.playRequest.value)
    {
        let playPointer = Math.max(0, Math.min(st.playPointer.peek(), st.history.length - 1));
        const pv =  st.playing.peek();
        switch (pv)
        {
            case PlayState.Forward: case PlayState.NextForward: case PlayState.SeekForward:
                if (pv == PlayState.SeekForward)
                    playPointer = st.history.length - 1;
                else
                    playPointer += 1;

                if (playPointer < st.history.length)
                {
                    showSceneAt(playPointer);
                    batch(() => {
                        st.playPointer.value = playPointer;
                        st.playRequest.value = false;
                        st.playing.value = pv == PlayState.NextForward || pv == PlayState.SeekForward ? PlayState.None : pv;
                    })
                }
                else
                    batch(() => {
                        st.playPointer.value = st.history.length - 1;
                        st.playing.value = (pv == PlayState.Forward || pv == PlayState.NextForward) && st.computing.peek() ? PlayState.ForwardWaiting : PlayState.None;
                        st.playRequest.value = false;
                    });
                break;
            case PlayState.ForwardWaiting: {
                //Follow the newest frame that has actually ARRIVED.
                //
                //This used to be `playPointer + 1`, unbounded - the only branch here that does not
                //check where it is going. At the end of a run the playhead therefore came to rest
                //one past the last frame. Nothing threw, because every reader clamps, but the
                //transport was left with "Previous frame" disabled over a perfectly good history
                //and the clock reporting a step that did not exist.
                //
                //`+ 1` is also no longer the right target. The timeline is filled in from the run
                //index while the run computes, so there are entries AHEAD of what has been sent -
                //stored frames with no payload. Advancing onto one of those would put the playhead
                //on a frame the preview handler is not drawing and make the clock run ahead of the
                //picture. The transport should behave like a player buffering: the slider spans
                //what exists, the playhead sits on what has arrived.
                const arrived = lastReceivedIndex >= 0 && lastReceivedIndex < st.history.length
                    ? lastReceivedIndex
                    : Math.min(playPointer + 1, st.history.length - 1);
                const more = st.computing.peek();
                batch(() => {
                    st.playPointer.value = Math.max(0, arrived);
                    st.playRequest.value = false;
                    //Nothing further is coming, so stop waiting for it. Staying armed is what left
                    //a finished run permanently "playing".
                    st.playing.value = more ? PlayState.ForwardWaiting : PlayState.None;
                });
                break;
            }
            case PlayState.Backward: case PlayState.NextBackward: case PlayState.SeekBackward:
                if (pv == PlayState.SeekBackward)
                    playPointer = 0;
                else
                    playPointer -= 1;

                if (playPointer >= 0)
                {
                    batch(() => {
                        st.playPointer.value = playPointer;
                        showSceneAt(playPointer);
                        st.playRequest.value = false;
                        st.playing.value = pv == PlayState.Backward ? PlayState.Backward : PlayState.None;
                    });
                }
                else
                    batch(() => {
                        st.playPointer.value = 0;
                        st.playing.value = PlayState.None;
                        st.playRequest.value = false;
                    });
                break;
            case PlayState.Seek:
                showSceneAt(playPointer);
                batch(() => {
                    st.playRequest.value = false;
                    st.playing.value = PlayState.None;
                })
                break;
            default: st.playRequest.value = false;
        }
    }
});

/**
 * How many of the most recent frames stay uncompressed.
 *
 * Compression is what makes retrieval asynchronous, and asynchrony is what the playback state
 * machine cannot absorb - a preact effect cannot be async and `batch()` cannot span an await.
 * Keeping a window of recent frames raw means sequential playback and single-stepping, which is
 * what the viewport does almost all of the time, never leave the synchronous path at all. Only
 * scrubbing back into old history pays for a decompress.
 */
const HOT_FRAMES = 8;

/** Frames below this index have been offered to the compressor already. */
let compressFrontier = 0;
let compressing = false;

/** Invalidates any decompression still in flight. Bumped whenever history is replaced. */
let sceneRequestToken = 0;

function resetCompression() {
    compressFrontier = 0;
    compressing = false;
    ++sceneRequestToken;
}

function scheduleCompression() {
    if (compressing || !canDeflate()) return;
    compressing = true;
    //Idle rather than immediate: the frame that just arrived is about to be decoded and drawn,
    //and compressing an older one must not compete with that.
    const run = () => { void drainCompression(); };
    if (typeof requestIdleCallback === 'function') requestIdleCallback(run, { timeout: 2000 });
    else setTimeout(run, 0);
}

async function drainCompression() {
    try {
        while (compressFrontier < st.history.length - HOT_FRAMES) {
            const i = compressFrontier;
            const e = st.history[i];
            if (!e || !e.s || !e.plain) { ++compressFrontier; continue; }

            const packed = await deflateBytes(e.s);
            //A run may have restarted, or a session loaded, while that await was outstanding.
            if (st.history[i] !== e) return;

            //Keep whichever is smaller. Compression can lose on a tiny frame - the six-byte zlib
            //wrapper alone outweighs what there is to gain on the empty t=0 scene - and storing
            //the larger one while flagging it compressed would corrupt it on the way back.
            if (packed.byteLength < e.s.byteLength) {
                st.historySize.value -= e.s.byteLength - packed.byteLength;
                e.s = packed;
                e.plain = false;
            }
            ++compressFrontier;
        }
    } finally { compressing = false; }
}

/** Moves a cache hit to the young end of the LRU. */
function touchCache(i: number): PlantModel[] | undefined {
    const hit = sceneCache.get(i);
    if (!hit) return undefined;
    //A Map iterates in insertion order, which is all the ordering an LRU needs.
    sceneCache.delete(i);
    sceneCache.set(i, hit);
    return hit;
}

/**
 * The scene at `index` if it can be had without awaiting, otherwise undefined.
 *
 * This is the path the playback machine takes: a decoded frame still in the LRU, or a frame in
 * the hot window that has not been compressed yet.
 */
export function sceneAtSync(index: number): PlantModel[] | undefined {
    const i = Math.min(index, st.history.length - 1);
    if (i < 0) return [];

    const hit = touchCache(i);
    if (hit) return hit;

    const e = st.history[i];
    //No payload means it was evicted to the server; not plain means it is compressed. Either way
    //the caller has to go asynchronous.
    if (!e || !e.s || !e.plain) return undefined;

    const decoded = new BinaryReader(e.s).readAgroScene();
    cacheScene(i, decoded);
    return decoded;
}

/**
 * The scene at `index`, decompressing first if it has been packed away.
 *
 * Exported because the offline animation renderer iterates history independently of the playback
 * state machine, and is already asynchronous throughout.
 */
/**
 * Re-fetches an evicted frame from the run store.
 *
 * The bytes are stored deflated and served with `Content-Encoding: deflate`, so the browser
 * inflates them on the way in and there is nothing to undo here. Frames are immutable once
 * written, so the HTTP cache holds the working set without the client managing one.
 */
async function fetchFrame(step: number): Promise<Uint8Array> {
    const runId = st.runId.peek();
    if (!runId) return new Uint8Array(0);
    try {
        const res = await fetch(`${location.protocol}//${BackendURI}/simulation/run/${runId}/frame/${step}?format=2`);
        if (!res.ok) return new Uint8Array(0);
        return new Uint8Array(await res.arrayBuffer());
    } catch (err) {
        console.warn(`Could not fetch frame ${step} of run ${runId}:`, err);
        return new Uint8Array(0);
    }
}

/**
 * The steps recorded in a run's frame index, in order.
 *
 * The format is fixed by `RunStore.WriteFrame` and this is the only thing that reads it, so it is
 * worth stating: **eight little-endian bytes per frame - the addressable step, then the stored
 * size**. Only the step is wanted here; the size is what makes a progress estimate possible
 * without fetching anything.
 *
 * The file is APPENDED to while the run computes, so a read can catch it mid-entry and come back
 * with a length that is not a multiple of eight. A trailing part-entry is dropped rather than
 * decoded: half a step number is a plausible-looking wrong step, and fetching it would return
 * some other frame that decodes perfectly. The frames still arriving on the socket carry the
 * remainder anyway.
 */
export function decodeFrameIndex(buf: Uint8Array): number[] {
    const whole = Math.floor(buf.byteLength / 8);
    if (whole === 0) return [];
    const view = new DataView(buf.buffer, buf.byteOffset, whole * 8);
    const steps: number[] = new Array(whole);
    for (let i = 0; i < whole; ++i) steps[i] = view.getUint32(i * 8, true);
    return steps;
}

/**
 * Brings the timeline into line with what the server has actually stored.
 *
 * This is the eager half of "keep `t` on the client, stream `s`". `GET /run/{id}/index` returns
 * eight bytes per stored frame - the addressable step, then its stored size - so knowing the
 * shape of a 1,440-step run costs about 11 KB against the gigabytes its payloads occupy. Entries
 * the client does not already hold come back with no payload at all and are fetched one at a time
 * as the user scrubs onto them.
 *
 * Called in two situations, which is why it merges rather than replaces:
 *
 *  - after a reload, when the history is empty and the whole timeline has to come back;
 *  - when a run finishes, because the streamed history has HOLES the stored one does not. The
 *    server exports every step; the wire only carries the ones a `Preview` request happened to
 *    land on, so what the browser ended up with depended on how fast it was keeping up. A run
 *    that stored 1,440 frames and streamed 60 left the other 1,380 unreachable from the page
 *    that asked for them. Merging at the end is what makes the stored run and the visible run
 *    the same run.
 *
 * Resident payloads are matched by step. A changed checkpoint revision invalidates its tail.
 */
const frameRevisions = new Map<string, string>();
async function syncTimelineToIndex(runId: string, seekToEnd: boolean): Promise<number> {
    try {
        const res = await fetch(`${location.protocol}//${BackendURI}/simulation/run/${runId}/index`);
        if (!res.ok) return 0;
        const steps = decodeFrameIndex(new Uint8Array(await res.arrayBuffer()));
        if (st.runId.peek() !== runId) return 0;
        const revision = res.headers?.get('X-Agro-Frame-Revision') ?? '0';
        const replaced = frameRevisions.has(runId)
            ? frameRevisions.get(runId) !== revision
            : revision !== '0';
        frameRevisions.set(runId, revision);
        const restart = Number(res.headers?.get('X-Agro-Restart-Step') ?? 0);
        if (steps.length === 0 && !replaced) return 0;
        if (replaced) { clearSceneCache(); resetCompression(); }

        //A union keyed by step, not a positional zip and not a replacement.
        //
        //Keyed by step because the stored sequence has entries the streamed one does not, so
        //index-for-index would pair unrelated frames and mislabel every payload after the first
        //gap. A union rather than "take the server's list" because the reverse is also possible:
        //with a frame stride the client is sent previews of steps that were never stored, and
        //those are real frames it already holds. Neither side is a superset of the other.
        const held = new Map<number, { t: number, s: Uint8Array | undefined, plain: boolean }>();
        for (const e of st.history) if (e && (!replaced || e.t < restart)) held.set(e.t, e);
        for (const t of steps) if (!held.has(t)) held.set(t, { t, s: undefined, plain: true });
        if (!replaced && held.size === st.history.length) return st.history.length;

        const atPointer = st.history[st.playPointer.peek()];
        //Remembered by step before the array is replaced: `lastReceivedIndex` is a position, and
        //every position here is about to move.
        const receivedStep = lastReceivedIndex >= 0 && lastReceivedIndex < st.history.length
            ? st.history[lastReceivedIndex].t : -1;
        const merged = [...held.values()].sort((a, b) => a.t - b.t);

        st.history = merged;
        lastReceivedIndex = receivedStep < 0 ? -1 : merged.findIndex(e => e.t === receivedStep);
        //Where the user was, by step rather than by position - the positions have just moved.
        const restoredPointer = seekToEnd || !atPointer
            ? Math.max(0, merged.length - 1)
            : Math.max(0, merged.findIndex(e => e.t === atPointer.t));

        const pointerMoved = restoredPointer !== st.playPointer.peek();
        batch(() => {
            //Recomputed rather than adjusted. Zero bytes over hundreds of frames is not a
            //contradiction here - every payload is on the server - and it is exactly why the
            //transport bar cannot ask `historySize` whether there is anything to play.
            st.historySize.value = measureHistoryBytes(merged);
            st.historyCount.value = merged.length;
            st.evictedFrames.value = merged.reduce((n, e) => n + (e.s ? 0 : 1), 0);
            st.playPointer.value = restoredPointer;
        });
        //Only when the visible frame actually changed. This now runs repeatedly WHILE a run
        //streams, and redrawing the same frame every couple of seconds would fight the playback
        //machine for the renderer at exactly the scale where that is expensive.
        if (pointerMoved || replaced) showSceneAt(restoredPointer);
        console.log(`Timeline synced to ${merged.length} stored frames of run ${runId}.`);
        return merged.length;
    } catch (err) {
        console.warn(`Could not read the frame index of run ${runId}:`, err);
        return 0;
    }
}

/**
 * Warms the HTTP cache for a frame that is going to be needed shortly.
 *
 * Written for the animation exporter, where every frame used to be a network round trip that the
 * render had to wait for: fetch, inflate, decode, render, repeat, with nothing overlapping. The
 * frames are cached with revalidation, so a later read can reuse them after checking for a
 * resumed run's replacement tail - which means this needs no cache, no eviction and
 * no memory budget of its own. Deliberately fetching the BYTES and not decoding: a decoded scene
 * is thousands of objects and tens of megabytes, and buffering those ahead is what the frame
 * source has always been right to refuse.
 *
 * Silent about everything. A prefetch that fails costs nothing; the real fetch will report it.
 */
export async function prefetchFrame(index: number): Promise<void> {
    const runId = st.runId.peek();
    if (!runId || index < 0 || index >= st.history.length) return;
    const e = st.history[index];
    if (!e || e.s) return;
    try {
        const res = await fetch(`${location.protocol}//${BackendURI}/simulation/run/${runId}/frame/${e.t}?format=2`);
        //Drained rather than discarded: an unread body may never reach the cache.
        if (res.ok) await res.arrayBuffer();
    } catch { /* the real read will say so */ }
}

/**
 * The raw V7 bytes for one history entry, whatever state it is in.
 *
 * Three cases and they are easy to conflate: held raw, held compressed, or evicted to the server.
 * save() and the .prim download both need the raw bytes and neither should have to know which.
 */
async function rawFrameBytes(e: { t: number, s: Uint8Array | undefined, plain: boolean }): Promise<Uint8Array> {
    if (!e.s) {
        const local = localArchiveFrame(e);
        if (local) { const frame = await local; return frame.plain ? frame.bytes : inflateBytes(frame.bytes); }
        return fetchFrame(e.t);
    }
    return e.plain ? e.s : inflateBytes(e.s);
}

export async function sceneAt(index: number): Promise<PlantModel[]> {
    const ready = sceneAtSync(index);
    if (ready) return ready;

    const i = Math.min(index, st.history.length - 1);
    if (i < 0) return [];
    const e = st.history[i];
    if (!e) return [];

    const raw = await rawFrameBytes(e);
    if (!raw.length) return [];
    //If history was replaced while inflating, those bytes describe a scene that no longer
    //exists. Fall back to whatever is there now rather than rendering the old run.
    if (st.history[i] !== e) return sceneAtSync(index) ?? [];

    const decoded = new BinaryReader(raw).readAgroScene();
    cacheScene(i, decoded);
    return decoded;
}

/**
 * Puts the frame at `index` on screen.
 *
 * The synchronous case writes `scene` immediately, which is what every caller inside a `batch()`
 * and the offline renderer's rebuild assumption rely on. A cold frame resolves later, and the
 * token guards the one hazard that introduces: dragging the timeline fast issues several
 * requests, and without it the slowest could land last and leave the wrong frame showing.
 */
function showSceneAt(index: number) {
    const token = ++sceneRequestToken;
    const ready = sceneAtSync(index);
    if (ready) { st.scene.value = ready; return; }

    void sceneAt(index).then(scene => {
        if (token === sceneRequestToken) st.scene.value = scene;
    });
}


/**
 * Decoded scenes, keyed by history index, bounded by total primitive count rather than by
 * entry count.
 *
 * A budget in entries cannot work here: one timestep of a seedling is a few dozen primitives
 * and one of a mature stand is tens of thousands, so any fixed entry count is either useless
 * early or hundreds of megabytes late. Counting primitives makes the cache hold many small
 * frames or few large ones, which is the behaviour wanted in both cases.
 *
 * This does nothing for straight playback, where the pointer only ever advances onto a frame
 * that has not been seen. It is for scrubbing - dragging the timeline back and forth over the
 * same span - and for stepping back a frame to compare, which were re-decoding every time.
 *
 * The budget was 200,000, which made the cache INERT at production scale: a 4,134-plant frame is
 * about 674,000 primitives, so `size > budget` refused every single frame and every scrub paid a
 * full decode. It now sits above one mature frame. Note a decoded primitive costs ~365 bytes -
 * mostly V8 object headers on two small typed arrays - so this budget is roughly 550 MB of heap
 * at worst, and it is deliberately the largest single discretionary allocation the client makes.
 */
export const SCENE_CACHE_PRIMITIVES = 1500000;
const sceneCache = new Map<number, PlantModel[]>();
let sceneCachePrimitives = 0;

function cacheScene(index: number, scene: PlantModel[]) {
    let size = 0;
    for (const plant of scene) size += plant.primitives.length;

    //A single frame larger than the whole budget is not worth evicting everything for.
    if (size > SCENE_CACHE_PRIMITIVES) return;

    dropCachedScene(index);
    sceneCache.set(index, scene);
    sceneCachePrimitives += size;

    while (sceneCachePrimitives > SCENE_CACHE_PRIMITIVES && sceneCache.size > 1) {
        const oldest = sceneCache.keys().next();
        if (oldest.done) break;
        const evicted = sceneCache.get(oldest.value)!;
        for (const plant of evicted) sceneCachePrimitives -= plant.primitives.length;
        sceneCache.delete(oldest.value);
    }
}

function dropCachedScene(index: number) {
    const old = sceneCache.get(index);
    if (!old) return;
    for (const plant of old) sceneCachePrimitives -= plant.primitives.length;
    sceneCache.delete(index);
}

/**
 * Drops every cached scene. Must be called whenever `history` is replaced or truncated, since
 * the cache is keyed by index and a new run reuses indices from zero - a stale entry would
 * render a previous simulation's plants and look like a decoder bug.
 */
export function clearSceneCache() {
    sceneCache.clear();
    sceneCachePrimitives = 0;
}
