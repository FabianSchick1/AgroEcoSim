type MouseInput = {
    clientX: number; clientY: number; button: number;
    ctrlKey?: boolean; shiftKey?: boolean; altKey?: boolean; metaKey?: boolean;
};

const primary = (e: MouseInput) => e.button === 0 && !e.ctrlKey && !e.shiftKey && !e.altKey && !e.metaKey;

/** Distinguish a click from navigation, including a drag that returns to its start. */
export class SelectionGesture {
    private press: { x: number; y: number; dragged: boolean } | undefined;
    private previousClick = false;
    private doubleClick = false;

    down(e: MouseInput): boolean {
        this.press = primary(e) ? { x: e.clientX, y: e.clientY, dragged: false } : undefined;
        if (!this.press) this.previousClick = false;
        this.doubleClick = false;
        return !!this.press;
    }

    move(e: Pick<MouseInput, 'clientX' | 'clientY'>) {
        const p = this.press;
        if (p && (e.clientX - p.x) ** 2 + (e.clientY - p.y) ** 2 > 25) p.dragged = true;
    }

    up(e: MouseInput): boolean | undefined {
        const p = this.press;
        this.move(e);
        this.press = undefined;
        if (!p) return undefined;
        const clicked = primary(e) && !p.dragged;
        this.doubleClick = this.previousClick && clicked;
        this.previousClick = clicked;
        return clicked;
    }

    double(e: MouseInput) { return primary(e) && this.doubleClick; }

    cancel() {
        this.press = undefined;
        this.previousClick = this.doubleClick = false;
    }
}
