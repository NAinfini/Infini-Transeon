import { useCallback, useEffect, useMemo, useState } from 'react';
import { call, connect, errorCode, on } from './bridge/client';
import type { Language, RuntimeState, Settings, UpdateState } from './bridge/protocol';
import { I18nContext, makeTranslator, useT } from './i18n';
import { AppContext, stoppedRuntime, type AppState } from './state';
import { Flow } from './flow/Flow';
import { Advanced } from './advanced/Advanced';
import { Check, ErrorNotice, Modal, Spinner } from './ui';
import logoUrl from '../../../assets/brand/logo-small.svg';

type View = 'main' | 'advanced';

export function App() {
  const [boot, setBoot] = useState<{ appVersion: string; settings: Settings } | null>(null);
  const [bootError, setBootError] = useState<string | null>(null);
  const [runtime, setRuntime] = useState<RuntimeState>(stoppedRuntime);
  const [languages, setLanguages] = useState<{ source: Language[]; target: Language[] }>({ source: [], target: [] });
  const [view, setView] = useState<View>('main');
  const [openRequest, setOpenRequest] = useState<{ profileId: string; start: boolean; seq: number } | null>(null);

  useEffect(() => {
    let disposed = false;
    const offs = [
      on('runtime.state', (state) => setRuntime(state)),
      on('app.openProfile', (request) => {
        setView('main');
        setOpenRequest({ ...request, seq: Date.now() });
      }),
    ];
    (async () => {
      try {
        await connect();
        const hello = await call('app.hello', {});
        const [langs, state] = await Promise.all([call('languages.list', {}), call('runtime.state', {})]);
        if (disposed) return;
        setBoot({ appVersion: hello.appVersion, settings: hello.settings });
        setLanguages(langs);
        setRuntime(state);
      } catch (error) {
        setBootError(errorCode(error));
      }
    })();
    return () => {
      disposed = true;
      offs.forEach((off) => off());
    };
  }, []);

  const uiLanguage = boot?.settings.uiLanguage ?? 'en-US';
  const theme = boot?.settings.theme ?? 'system';
  useEffect(() => {
    document.documentElement.dataset.theme = theme;
    document.documentElement.lang = uiLanguage === 'zh-CN' ? 'zh-Hans' : 'en';
  }, [theme, uiLanguage]);

  const updateSettings = useCallback(async (patch: Partial<Settings>) => {
    const next = await call('settings.update', patch);
    setBoot((current) => (current ? { ...current, settings: next } : current));
    if (patch.uiLanguage) setLanguages(await call('languages.list', {}));
    return next;
  }, []);

  const t = useMemo(() => makeTranslator(uiLanguage), [uiLanguage]);
  const state: AppState | null = useMemo(
    () =>
      boot && {
        appVersion: boot.appVersion,
        settings: boot.settings,
        updateSettings,
        runtime,
        setRuntime,
        languages,
      },
    [boot, runtime, languages, updateSettings],
  );

  return (
    <I18nContext.Provider value={t}>
      {!state ? (
        <div className="main" style={{ display: 'grid', placeItems: 'center', minHeight: '60vh' }}>
          {bootError ? <ErrorNotice code={bootError} /> : <Spinner />}
        </div>
      ) : (
        <AppContext.Provider value={state}>
          <div className="shell">
            <TopBar view={view} onView={setView} runtime={runtime} />
            <main className="main">
              {view === 'main' ? <Flow openRequest={openRequest} /> : <Advanced />}
            </main>
          </div>
          <UpdatePrompt />
          <ClosePrompt />
        </AppContext.Provider>
      )}
    </I18nContext.Provider>
  );
}

function TopBar({ view, onView, runtime }: { view: View; onView: (view: View) => void; runtime: RuntimeState }) {
  const t = useT();
  const phase =
    runtime.phase !== 'running' ? runtime.phase : runtime.targetClosed ? 'targetClosed' : runtime.paused ? 'paused' : 'running';
  const tone = phase === 'running' ? 'ok' : phase === 'faulted' ? 'bad' : phase === 'paused' || phase === 'targetClosed' ? 'warn' : '';
  return (
    <header className="topbar">
      <div className="brand">
        <img className="brand-mark" src={logoUrl} alt="" />
        {t('appName')}
      </div>
      <span className={`pill ${tone}`} role="status" data-testid="runtime-status">
        {t(`status.${phase}`)}
        {runtime.profileName && phase !== 'stopped' ? ` · ${runtime.profileName}` : ''}
      </span>
      <span className="spacer" />
      {view === 'main' ? (
        <button className="btn btn-quiet" onClick={() => onView('advanced')}>
          {t('advanced')}
        </button>
      ) : (
        <button className="btn" onClick={() => onView('main')}>
          ← {t('backToMain')}
        </button>
      )}
    </header>
  );
}

function UpdatePrompt() {
  const t = useT();
  const [update, setUpdate] = useState<UpdateState | null>(null);
  const [accepted, setAccepted] = useState(false);
  const [busyError, setBusyError] = useState<string | null>(null);

  useEffect(() => {
    const offs = [
      on('update.prompt', (state) => {
        setAccepted(false);
        setBusyError(null);
        setUpdate(state);
      }),
      on('update.state', (state) => setUpdate((current) => (current ? state : current))),
    ];
    return () => offs.forEach((off) => off());
  }, []);

  if (!update) return null;
  const close = () => setUpdate(null);
  const respond = async (accept: boolean) => {
    try {
      if (accept) setAccepted(true);
      await call('update.respond', { accept });
      if (!accept) close();
    } catch (error) {
      setBusyError(errorCode(error));
    }
  };
  const failed = accepted && update.status === 'failed';
  return (
    <Modal
      open
      testId="update-prompt"
      title={t('update.title', { v: update.availableVersion ?? '' })}
      onClose={accepted && !failed ? undefined : () => (accepted ? close() : respond(false))}
      actions={
        !accepted ? (
          <>
            <button className="btn" onClick={() => respond(false)}>
              {t('update.notNow')}
            </button>
            <button className="btn btn-primary" autoFocus onClick={() => respond(true)}>
              {t('update.now')}
            </button>
          </>
        ) : failed || busyError ? (
          <button className="btn" autoFocus onClick={close}>
            {t('close')}
          </button>
        ) : null
      }
    >
      {!accepted ? (
        <>
          <p className="muted">{t('update.body', { current: update.currentVersion })}</p>
          {!update.signed && <div className="notice warn">{t('update.unsigned')}</div>}
        </>
      ) : failed || busyError ? (
        <div className="notice error" role="alert">
          {t('update.failed', { code: update.errorCode ?? busyError ?? '' })}
        </div>
      ) : (
        <div style={{ display: 'grid', gap: 12 }} role="status">
          <span className="muted">
            {update.status === 'readyToInstall' ? t('update.ready') : t('update.downloading')}
          </span>
          <div className="progress" />
        </div>
      )}
    </Modal>
  );
}

function ClosePrompt() {
  const t = useT();
  const [open, setOpen] = useState(false);
  const [remember, setRemember] = useState(true);
  useEffect(() => on('app.closeRequested', () => setOpen(true)), []);
  const choose = async (choice: 'tray' | 'exit' | 'cancel') => {
    setOpen(false);
    await call('app.closeChoice', { choice, remember: choice !== 'cancel' && remember });
  };
  return (
    <Modal
      open={open}
      title={t('close.title')}
      onClose={() => choose('cancel')}
      actions={
        <>
          <button className="btn btn-quiet" onClick={() => choose('cancel')}>
            {t('cancel')}
          </button>
          <button className="btn" onClick={() => choose('exit')}>
            {t('close.exit')}
          </button>
          <button className="btn btn-primary" autoFocus onClick={() => choose('tray')}>
            {t('close.tray')}
          </button>
        </>
      }
    >
      <p className="muted">{t('close.body')}</p>
      <Check checked={remember} onChange={setRemember} label={t('close.remember')} />
    </Modal>
  );
}
