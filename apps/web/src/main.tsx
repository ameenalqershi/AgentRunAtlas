import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { Client } from './api/client';
import { App } from './app/App';
import { navigate } from './app/router';
import './ui/styles.css';

// Take the one-time code out of the address before anything else can read or store it.
const code = /^#launch=([0-9a-f]{64})$/i.exec(location.hash)?.[1];
if (location.hash) history.replaceState(null, '', location.pathname);
// A new link in a tab that already shows Atlas changes only the part after the #, which loads nothing.
addEventListener('hashchange', () => {
  if (location.hash.startsWith('#launch=')) location.reload();
});

const client = new Client(sessionStorage);
createRoot(document.getElementById('root')!).render(<StrictMode><App client={client} launchCode={code} /></StrictMode>);

if ('serviceWorker' in navigator && import.meta.env.PROD) {
  void navigator.serviceWorker.register('/sw.js').catch(() => undefined);
  navigator.serviceWorker.addEventListener('message', (event: MessageEvent<{ type?: string; path?: string }>) => {
    if (event.data?.type === 'navigate' && event.data.path?.startsWith('/')) navigate(event.data.path);
  });
}
