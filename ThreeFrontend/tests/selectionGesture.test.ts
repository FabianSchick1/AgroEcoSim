import { SelectionGesture } from '../src/render/core/SelectionGesture';

const left = { clientX: 100, clientY: 100, button: 0 };

test('a primary click tolerates a little hand movement and selects only on release', () => {
    const gesture = new SelectionGesture();
    expect(gesture.down(left)).toBe(true);
    gesture.move({ clientX: 103, clientY: 102 });
    expect(gesture.up({ ...left, clientX: 103, clientY: 102 })).toBe(true);
    expect(gesture.up(left)).toBeUndefined();
});

test.each([1, 2])('button %i belongs to camera navigation', button => {
    const gesture = new SelectionGesture();
    const e = { ...left, button };
    expect(gesture.down(e)).toBe(false);
    expect(gesture.up(e)).toBeUndefined();
    expect(gesture.double(e)).toBe(false);
});

test.each(['shiftKey', 'ctrlKey', 'altKey', 'metaKey'])('%s does not select objects', key => {
    const gesture = new SelectionGesture();
    const e = { ...left, [key]: true };
    expect(gesture.down(e)).toBe(false);
    expect(gesture.up(e)).toBeUndefined();
});

test('a drag remains a drag after returning to the starting position', () => {
    const gesture = new SelectionGesture();
    gesture.down(left);
    gesture.move({ clientX: 120, clientY: 100 });
    gesture.move(left);
    expect(gesture.up(left)).toBe(false);
});

test('release displacement is checked even when no move event was delivered', () => {
    const gesture = new SelectionGesture();
    gesture.down(left);
    expect(gesture.up({ ...left, clientY: 110 })).toBe(false);
});

test('two completed clicks allow double-click selection, two drags do not', () => {
    const gesture = new SelectionGesture();
    for (let i = 0; i < 2; ++i) { gesture.down(left); gesture.up(left); }
    expect(gesture.double(left)).toBe(true);
    for (let i = 0; i < 2; ++i) {
        gesture.down(left); gesture.move({ clientX: 150, clientY: 100 }); gesture.up(left);
    }
    expect(gesture.double(left)).toBe(false);
});

test('leaving the viewport cancels the gesture', () => {
    const gesture = new SelectionGesture();
    gesture.down(left);
    gesture.cancel();
    expect(gesture.up(left)).toBeUndefined();
    expect(gesture.double(left)).toBe(false);
});
