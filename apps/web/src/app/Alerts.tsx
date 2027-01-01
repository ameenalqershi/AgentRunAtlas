import { useEffect, useRef, useState } from 'react';
import type { HostStatus } from '../api/types';
import { useResource } from '../api/useResource';
import { AlertRules } from './alertRules';

const STORAGE = 'atlas.alerts';

/** Opt-in notifications while Atlas is open or installed and running. There is no push service. */
export function Alerts() {
  const supported = 'Notification' in window;
  const [on, setOn] = useState(() => supported && localStorage.getItem(STORAGE) === 'on' && Notification.permission === 'granted');
  const [message, setMessage] = useState('');
  const { data, stale } = useResource<HostStatus>(on ? '/status' : null);
  const rules = useRef(new AlertRules());

  useEffect(() => {
    if (!on || !data || stale) return;
    for (const alert of rules.current.next(data)) {
      if (document.visibilityState === 'visible' && document.hasFocus()) continue;
      const options = { body: alert.body, tag: alert.key, icon: '/icon-192.png', data: { path: alert.path } };
      void navigator.serviceWorker?.ready.then((registration) => registration.showNotification(alert.title, options));
    }
  }, [on, data, stale]);

  if (!supported) return null;
  const toggle = async () => {
    setMessage('');
    if (on) {
      localStorage.removeItem(STORAGE);
      rules.current = new AlertRules();
      return setOn(false);
    }
    const permission = await Notification.requestPermission();
    if (permission !== 'granted') return setMessage('The browser blocks notifications for this page.');
    localStorage.setItem(STORAGE, 'on');
    setOn(true);
  };
  return (
    <span className="alerts">
      <button type="button" className="text" aria-pressed={on} onClick={() => void toggle()} title="Notify me when a session needs attention or work stops"><span aria-hidden="true">{on ? "●" : "○"}</span> Alerts</button>
      {message && <span role="status" className="pop">{message}</span>}
    </span>
  );
}
