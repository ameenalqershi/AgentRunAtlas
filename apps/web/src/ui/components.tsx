import { useEffect, useRef, useState, type MouseEvent, type ReactNode } from 'react';
import type { Resource } from '../api/useResource';
import { navigate } from '../app/router';
import { ago, clock, words } from './format';

type Tone = 'good' | 'warning' | 'critical' | 'accent' | 'neutral';
const MARKS: Record<Tone, string> = { good: '●', warning: '▲', critical: '✕', accent: '◆', neutral: '○' };
const TONES: Record<string, Tone> = {
  active: 'good', running: 'good', watching: 'good', ready: 'good', completed: 'good', done: 'good', online: 'good', verified: 'good', passed: 'good', reachable: 'good', declared: 'good',
  waiting: 'warning', blocked: 'warning', degraded: 'warning', incomplete: 'warning', rotated: 'warning', capacity: 'warning', interrupted: 'warning', stale: 'warning', pending: 'neutral',
  failed: 'critical', error: 'critical', invalid: 'critical', offline: 'critical', rejected: 'critical', tampered: 'critical',
  reported: 'accent', inProgress: 'accent',
};

/** State is always a mark with a word, never colour alone. */
export function Status({ value, label }: { value: string; label?: string }) {
  const tone = TONES[value] ?? 'neutral';
  return <span className={`status ${tone}`}><i aria-hidden="true">{MARKS[tone]}</i><span>{label ?? words(value)}</span></span>;
}

let ticking = new Set<() => void>();
let timer: ReturnType<typeof setInterval> | undefined;
export function Time({ value }: { value: string | undefined }) {
  const [, tick] = useState(0);
  useEffect(() => {
    const listener = () => tick((n) => n + 1);
    ticking.add(listener);
    timer ??= setInterval(() => ticking.forEach((run) => run()), 5_000);
    return () => {
      ticking.delete(listener);
      if (ticking.size === 0) {
        clearInterval(timer);
        timer = undefined;
      }
    };
  }, []);
  return value ? <time dateTime={value} title={clock(value)}>{ago(value)}</time> : <span>never</span>;
}

export function Link({ to, children, className, ...rest }: { to: string; children: ReactNode; className?: string; 'aria-current'?: 'page' | undefined; title?: string }) {
  const open = (event: MouseEvent) => {
    if (event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    navigate(to);
  };
  return <a href={to} className={className} onClick={open} {...rest}>{children}</a>;
}

export function Empty({ title, children }: { title: string; children?: ReactNode }) {
  return <div className="empty"><strong>{title}</strong>{children && <p>{children}</p>}</div>;
}

/** One place for loading, missing, failed and stale states, so each view states them alike. */
export function Loaded<T>({ resource, what, children }: { resource: Resource<T>; what: string; children: (data: T) => ReactNode }) {
  const { data, error, stale, reload } = resource;
  if (data === undefined) {
    if (!error) return <div className="loading" role="status">Loading {what}…</div>;
    return (
      <div className="empty" role="alert">
        <strong>{error.status === 404 ? 'Not found' : `Cannot load ${what}`}</strong>
        <p>{error.status === 404 ? 'It does not exist, or you cannot see it.' : error.message}</p>
        {error.status !== 404 && <button type="button" onClick={reload}>Try again</button>}
      </div>
    );
  }
  return (
    <>
      {stale && <div className="notice warning" role="status"><span aria-hidden="true">▲</span> These {what} may be out of date. {error?.message} <button type="button" className="text" onClick={reload}>Try again</button></div>}
      {children(data)}
    </>
  );
}

export function Panel({ title, aside, children, className = '' }: { title: string; aside?: ReactNode; children: ReactNode; className?: string }) {
  return (
    <section className={`panel ${className}`} aria-label={title}>
      <header><h2>{title}</h2>{aside}</header>
      {children}
    </section>
  );
}

/** Confirmation inside the page. The native element handles focus and Escape. */
export function Dialog({ title, open, onClose, children }: { title: string; open: boolean; onClose: () => void; children: ReactNode }) {
  const element = useRef<HTMLDialogElement>(null);
  useEffect(() => {
    if (open && !element.current?.open) element.current?.showModal();
    if (!open && element.current?.open) element.current.close();
  }, [open]);
  return <dialog ref={element} onClose={onClose} aria-label={title}><h2>{title}</h2>{open && children}</dialog>;
}

export const Provenance = ({ value }: { value: string }) => <span className="tag" title={PROVENANCE[value]}>{words(value)}</span>;
const PROVENANCE: Record<string, string> = {
  reported: 'Stated by the agent or its log. Not checked.',
  observed: 'Seen by the host in the file system or Git.',
  inferred: 'Derived from other data. Not stated by any source.',
  declared: 'Written in PLAN.md.',
  verified: 'Checked against an independent source.',
  unknown: 'No source states this.',
};
