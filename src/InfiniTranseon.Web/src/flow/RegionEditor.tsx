import { useRef, useState, type KeyboardEvent, type PointerEvent } from 'react';
import type { NormalizedRect } from '../bridge/protocol';
import { useT } from '../i18n';
import { Icon } from '../ui';

const MIN = 0.02;
const clamp = (v: number, lo = 0, hi = 1) => Math.min(hi, Math.max(lo, v));

type Drag =
  | { kind: 'draw'; x0: number; y0: number }
  | { kind: 'move'; index: number; dx: number; dy: number }
  | { kind: 'resize'; index: number };

/**
 * Draws and edits normalized rectangles over a still frame. Pointer: drag on empty space draws,
 * drag a box moves it, drag the corner handle resizes. Keyboard: arrow keys nudge the selected box
 * (Shift = larger steps, Alt = resize), Delete removes it.
 */
export function RegionEditor(props: {
  imageUrl: string;
  rects: NormalizedRect[];
  onChange: (rects: NormalizedRect[]) => void;
  selected: number | null;
  onSelect: (index: number | null) => void;
}) {
  const t = useT();
  const stage = useRef<HTMLDivElement>(null);
  const [drag, setDrag] = useState<Drag | null>(null);
  const { rects, onChange, selected, onSelect } = props;

  const point = (event: PointerEvent) => {
    const box = stage.current!.getBoundingClientRect();
    return { x: clamp((event.clientX - box.left) / box.width), y: clamp((event.clientY - box.top) / box.height) };
  };

  const update = (index: number, rect: NormalizedRect) =>
    onChange(rects.map((r, i) => (i === index ? rect : r)));

  const onPointerDown = (event: PointerEvent<HTMLDivElement>) => {
    if (event.button !== 0) return;
    const p = point(event);
    const target = event.target as HTMLElement;
    const index = target.closest<HTMLElement>('[data-index]')?.dataset.index;
    stage.current!.setPointerCapture(event.pointerId);
    if (index !== undefined) {
      const i = Number(index);
      onSelect(i);
      if (target.classList.contains('handle')) setDrag({ kind: 'resize', index: i });
      else setDrag({ kind: 'move', index: i, dx: p.x - rects[i].x, dy: p.y - rects[i].y });
      return;
    }
    const next = [...rects, { x: p.x, y: p.y, width: 0, height: 0 }];
    onChange(next);
    onSelect(next.length - 1);
    setDrag({ kind: 'draw', x0: p.x, y0: p.y });
  };

  const onPointerMove = (event: PointerEvent<HTMLDivElement>) => {
    if (!drag) return;
    const p = point(event);
    if (drag.kind === 'draw') {
      update(rects.length - 1, {
        x: Math.min(drag.x0, p.x),
        y: Math.min(drag.y0, p.y),
        width: Math.abs(p.x - drag.x0),
        height: Math.abs(p.y - drag.y0),
      });
    } else if (drag.kind === 'move') {
      const r = rects[drag.index];
      update(drag.index, { ...r, x: clamp(p.x - drag.dx, 0, 1 - r.width), y: clamp(p.y - drag.dy, 0, 1 - r.height) });
    } else {
      const r = rects[drag.index];
      update(drag.index, { ...r, width: clamp(p.x - r.x, MIN, 1 - r.x), height: clamp(p.y - r.y, MIN, 1 - r.y) });
    }
  };

  const onPointerUp = () => {
    if (drag?.kind === 'draw') {
      const last = rects[rects.length - 1];
      if (!last || last.width < MIN || last.height < MIN) {
        onChange(rects.slice(0, -1));
        onSelect(null);
      }
    }
    setDrag(null);
  };

  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    if (selected === null || !rects[selected]) return;
    const r = rects[selected];
    if (event.key === 'Delete' || event.key === 'Backspace') {
      onChange(rects.filter((_, i) => i !== selected));
      onSelect(null);
      event.preventDefault();
      return;
    }
    const step = event.shiftKey ? 0.05 : 0.01;
    const dir: Record<string, [number, number]> = {
      ArrowLeft: [-step, 0],
      ArrowRight: [step, 0],
      ArrowUp: [0, -step],
      ArrowDown: [0, step],
    };
    const d = dir[event.key];
    if (!d) return;
    event.preventDefault();
    if (event.altKey) {
      update(selected, { ...r, width: clamp(r.width + d[0], MIN, 1 - r.x), height: clamp(r.height + d[1], MIN, 1 - r.y) });
    } else {
      update(selected, { ...r, x: clamp(r.x + d[0], 0, 1 - r.width), y: clamp(r.y + d[1], 0, 1 - r.height) });
    }
  };

  return (
    <div
      ref={stage}
      className="stage drawing"
      role="application"
      aria-label={t('step2.canvasLabel')}
      tabIndex={0}
      data-testid="region-stage"
      onPointerDown={onPointerDown}
      onPointerMove={onPointerMove}
      onPointerUp={onPointerUp}
      onPointerCancel={onPointerUp}
      onKeyDown={onKeyDown}
    >
      <img src={props.imageUrl} alt="" draggable={false} />
      {rects.map((r, i) => (
        <div
          key={i}
          data-index={i}
          className="rect"
          aria-selected={selected === i}
          style={{ left: `${r.x * 100}%`, top: `${r.y * 100}%`, width: `${r.width * 100}%`, height: `${r.height * 100}%` }}
        >
          <span className="tag">{t('step2.area', { n: i + 1 })}</span>
          {selected === i && <span className="handle" />}
        </div>
      ))}
    </div>
  );
}

export function AreaList(props: {
  rects: NormalizedRect[];
  selected: number | null;
  onSelect: (index: number) => void;
  onRemove: (index: number) => void;
}) {
  const t = useT();
  return (
    <ul className="area-list">
      {props.rects.map((r, i) => (
        <li key={i} className={props.selected === i ? 'selected' : ''}>
          <button className="label" onClick={() => props.onSelect(i)}>
            {t('step2.area', { n: i + 1 })}{' '}
            <span className="subtle">
              {Math.round(r.width * 100)}% × {Math.round(r.height * 100)}%
            </span>
          </button>
          <button className="btn btn-quiet btn-small" aria-label={t('step2.removeArea', { n: i + 1 })} onClick={() => props.onRemove(i)}>
            {Icon.close}
          </button>
        </li>
      ))}
    </ul>
  );
}
