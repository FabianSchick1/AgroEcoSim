/**
 * How the coordinates of a facade model are read. Mirrors `FieldModelFrame` in Agro/Environment/FacadeFit.cs.
 *
 * `unit` is metres per unit of the file. `fit` is the one uniform size correction, 1 unless the user
 * asked for it. Both apply to everything in the model's coordinates: trays, soil, panels and seeds.
 * The plants themselves stay in metres.
 */
export type FieldModelFrame = { unit: number; up: 'Z' | 'Y'; fit: number };

export const DEFAULT_FRAME: FieldModelFrame = { unit: 1, up: 'Z', fit: 1 };

/** Limits of `fit`; the server refuses anything outside. */
export const MIN_FIT = 0.8, MAX_FIT = 1.25;

/** What the server answers to an uploaded or re-read model. */
export type FieldModelReading = { id: string | null; hash: string | null; frame: FieldModelFrame; certain: boolean; message: string };

export const scaleOf = (frame: FieldModelFrame) => frame.unit * frame.fit;

export function readFrame(json: any): FieldModelFrame {
    const unit = json?.unit ?? json?.Unit, fit = json?.fit ?? json?.Fit, up = json?.up ?? json?.Up;
    return {
        unit: Number.isFinite(unit) && unit > 0 ? unit : 1,
        up: up === 'Y' || up === 1 ? 'Y' : 'Z',
        fit: Number.isFinite(fit) && fit > 0 ? fit : 1,
    };
}

/** A point of the file in the scene: metres, +Y up, -Z out of a Z-up model's +Y. */
export function fromFile(p: { x: number; y: number; z: number }, frame: FieldModelFrame) {
    const k = scaleOf(frame);
    return frame.up === 'Y' ? { x: k * p.x, y: k * p.y, z: k * p.z } : { x: k * p.x, y: k * p.z, z: -k * p.y };
}

const units = new Map<number, string>([[1, 'metres'], [0.01, 'centimetres'], [0.001, 'millimetres'], [0.0254, 'inches'], [0.3048, 'feet']]);

export const unitName = (unit: number) => units.get(unit) ?? `units of ${unit} m`;
