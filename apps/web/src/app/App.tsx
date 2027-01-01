import { useEffect, useMemo, useRef, useState, useSyncExternalStore, type FormEvent } from 'react';
import type { Client } from '../api/client';
import { Live } from '../api/live';
import type { HostStatus } from '../api/types';
import { ApiContext, useApi, useResource } from '../api/useResource';
import { SessionsView } from '../features/dashboard/SessionsView';
import { FilesView } from '../features/files/FilesView';
import { FleetView } from '../features/fleet/FleetView';
import { MapView } from '../features/graph/MapView';
import { InsightsView } from '../features/insights/InsightsView';
import { ProjectsView } from '../features/projects/ProjectsView';
import { RepositoryView } from '../features/repository/RepositoryView';
import { TasksView } from '../features/tasks/TasksView';
import { Alerts } from './Alerts';
import { Empty, Link, Loaded } from '../ui/components';
import { navigate, projectPath, TABS, useRoute, type Tab } from './router';

const TAB_NAMES: Record<Tab, string> = { sessions: 'Sessions', tasks: 'Tasks', map: 'Map', files: 'Files', insights: 'Insights', repository: 'Repository' };
// File names, plans, Git data and evidence stay on the project's own computer.
const HUB_TABS: readonly Tab[] = ['sessions', 'insights'];

// One redemption for each code, also when React mounts the component twice in development.
let redemption: Promise<void> | undefined;

export function App({ client, launchCode }: { client: Client; launchCode: string | undefined }) {
  const signedIn = useSyncExternalStore(client.subscribe, client.isSignedIn);
  const [pending, setPending] = useState(launchCode !== undefined);
  const [error, setError] = useState<string>();
  useEffect(() => {
    if (!launchCode) return;
    redemption ??= client.redeem(launchCode);
    redemption.catch((reason: unknown) => setError(reason instanceof Error ? reason.message : 'Sign-in failed.')).finally(() => setPending(false));
  }, [client, launchCode]);
  if (pending) return <div className="loading page" role="status">Signing in…</div>;
  return signedIn ? <Shell client={client} /> : <SignIn client={client} error={error} />;
}

function SignIn({ client, error }: { client: Client; error: string | undefined }) {
  const [message, setMessage] = useState(error);
  const submit = async (event: FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    const code = /([0-9a-f]{64})\s*$/i.exec(String(new FormData(event.currentTarget).get('code')))?.[1];
    if (!code) return setMessage('Paste the whole link that the command printed.');
    try {
      await client.redeem(code);
    } catch (reason) {
      setMessage(reason instanceof Error ? reason.message : 'Sign-in failed.');
    }
  };
  return (
    <main className="signin">
      <img src="/icon.svg" alt="" width="48" height="48" />
      <h1>AgentRunAtlas</h1>
      <p>Run <code>agentrunatlas open</code> in a terminal on the computer that hosts Atlas. It opens this page signed in.</p>
      <form onSubmit={(event) => void submit(event)}>
        <label htmlFor="code">Or paste the link from <code>agentrunatlas open --print</code></label>
        <div className="row"><input id="code" name="code" autoComplete="off" spellCheck={false} required /><button type="submit" className="primary">Sign in</button></div>
      </form>
      {message && <p className="notice critical" role="alert"><span aria-hidden="true">✕</span> {message}</p>}
    </main>
  );
}

function Shell({ client }: { client: Client }) {
  const live = useMemo(() => new Live(client), [client]);
  useEffect(() => live.start(), [live]);
  return <ApiContext.Provider value={useMemo(() => ({ client, live }), [client, live])}><Layout /></ApiContext.Provider>;
}

function Layout() {
  const { client, live } = useApi();
  const route = useRoute();
  const status = useResource<HostStatus>('/status');
  const connection = useSyncExternalStore(live.subscribe, live.getState);
  const project = route.page === 'project' ? status.data?.projects.find((p) => p.id === route.project) : undefined;
  useEffect(() => {
    document.title = project ? `${project.name} · AgentRunAtlas` : 'AgentRunAtlas';
  }, [project]);
  const hub = status.data?.role === 'hub';
  // On a phone the tabs scroll sideways, so the current one can start outside the view.
  const tabs = useRef<HTMLElement>(null);
  const tab = route.page === 'project' ? route.tab : route.page;
  useEffect(() => {
    tabs.current?.querySelector('[aria-current]')?.scrollIntoView({ block: 'nearest', inline: 'nearest' });
  }, [tab, hub]);

  return (
    <>
      <a className="skip" href="#content">Skip to content</a>
      <header className="bar">
        <Link to="/" className="brand" title="All projects"><img src="/icon.svg" alt="" width="24" height="24" /><span>AgentRunAtlas</span></Link>
        <label className="picker">
          <span className="sr">Project</span>
          <select value={route.page === 'project' ? route.project : ''} onChange={(event) => navigate(event.target.value ? projectPath(event.target.value, route.page === 'project' ? route.tab : 'sessions') : '/')}>
            <option value="">All projects</option>
            {status.data?.projects.map((p) => <option key={p.id} value={p.id}>{p.name}{hub && p.nodeId ? ` (${status.data?.nodes.find((n) => n.id === p.nodeId)?.name ?? 'node'})` : ''}</option>)}
          </select>
        </label>
        <span className="grow" />
        <span className={`live ${connection}`} role="status" aria-live="polite"><span aria-hidden="true" className="dot" />{connection === 'live' ? 'Live' : connection === 'offline' ? 'Offline' : 'Connecting'}</span>
        <Alerts />
        <ThemeButton />
        <button type="button" className="text" onClick={() => void client.signOut()}>Sign out</button>
      </header>
      {(route.page === 'project' || hub) && (
        <nav ref={tabs} className="tabs" aria-label="Views">
          {route.page === 'project'
            ? TABS.filter((tab) => !hub || HUB_TABS.includes(tab)).map((tab) => <Link key={tab} to={projectPath(route.project, tab)} aria-current={tab === route.tab ? 'page' : undefined}>{TAB_NAMES[tab]}</Link>)
            : <><Link to="/" aria-current={route.page === 'projects' ? 'page' : undefined}>Projects</Link><Link to="/fleet" aria-current={route.page === 'fleet' ? 'page' : undefined}>Fleet</Link></>}
        </nav>
      )}
      <main id="content" tabIndex={-1}>
        {connection === 'offline' && <div className="notice warning" role="status"><span aria-hidden="true">▲</span> The live connection is down. The last data stays visible while Atlas reconnects.</div>}
        {route.page === 'missing' ? <Empty title="Page not found"><Link to="/">All projects</Link></Empty>
          : route.page === 'project' && hub && !HUB_TABS.includes(route.tab) ? <Empty title="Not available on a hub">The map, files, tasks and repository stay on the project's own computer. <Link to={projectPath(route.project, 'sessions')}>Open its sessions</Link></Empty>
          : route.page === 'project' ? <ProjectPage key={route.project} project={route.project} tab={route.tab} item={route.item} hub={hub} />
          : <Loaded resource={status} what="projects">{(data) => route.page === 'fleet' ? <FleetView status={data} /> : <ProjectsView status={data} />}</Loaded>}
      </main>
    </>
  );
}

function ProjectPage({ project, tab, item, hub }: { project: string; tab: Tab; item: string | undefined; hub: boolean }) {
  switch (tab) {
    case 'sessions': return <SessionsView project={project} selected={item} />;
    case 'tasks': return <TasksView project={project} />;
    case 'insights': return <InsightsView project={project} hub={hub} />;
    case 'map': return <MapView project={project} selected={item} />;
    case 'files': return <FilesView project={project} prefix={item ?? ''} />;
    case 'repository': return <RepositoryView project={project} />;
  }
}

function ThemeButton() {
  const [theme, setTheme] = useState(() => localStorage.getItem('atlas.theme') ?? 'system');
  useEffect(() => {
    if (theme === 'system') delete document.documentElement.dataset.theme;
    else document.documentElement.dataset.theme = theme;
    localStorage.setItem('atlas.theme', theme);
  }, [theme]);
  const next = theme === 'system' ? 'dark' : theme === 'dark' ? 'light' : 'system';
  const names = { system: 'Auto theme', dark: 'Dark theme', light: 'Light theme' };
  const name = names[theme as keyof typeof names] ?? names.system;
  return <button type="button" className="text hide-small" onClick={() => setTheme(next)} aria-label={`${name}. Change to ${names[next].toLowerCase()}.`}>{name}</button>;
}
