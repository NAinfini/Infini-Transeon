import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { call, errorCode } from '../bridge/client';
import type { CaptureTarget, NormalizedRect, ProfileSummary, Provider, Snapshot, TriggerMode } from '../bridge/protocol';
import { useT } from '../i18n';
import { isActive, useApp } from '../state';
import { Check, ErrorNotice, Field, Icon, Spinner } from '../ui';
import { AddCustomService } from './AddCustomService';
import { AreaList, RegionEditor } from './RegionEditor';
import { ServiceKey } from './ServiceKey';

type Step = 1 | 2 | 3;
const WHOLE: NormalizedRect = { x: 0, y: 0, width: 1, height: 1 };

export function Flow({ openRequest }: { openRequest: { profileId: string; start: boolean; seq: number } | null }) {
  const app = useApp();
  const [profiles, setProfiles] = useState<ProfileSummary[]>([]);
  const [startError, setStartError] = useState<string | null>(null);

  const loadProfiles = useCallback(async () => {
    try {
      setProfiles(await call('profiles.list', {}));
    } catch (error) {
      setStartError(errorCode(error));
    }
  }, []);
  useEffect(() => {
    void loadProfiles();
  }, [loadProfiles, app.runtime.phase]);

  const startProfile = useCallback(
    async (profileId: string) => {
      setStartError(null);
      try {
        app.setRuntime(await call('runtime.start', { profileId }));
      } catch (error) {
        setStartError(errorCode(error));
      }
    },
    [app],
  );

  useEffect(() => {
    if (openRequest?.start) void startProfile(openRequest.profileId);
  }, [openRequest, startProfile]);

  // The setup stays mounted (hidden) while the engine starts, so a failed start returns the player to
  // step 3 with every choice intact. Only a run that actually started begins the next setup afresh.
  const [setupKey, setSetupKey] = useState(0);
  const [setupFailed, setSetupFailed] = useState(false);
  const ran = useRef(false);
  const active = isActive(app.runtime);
  useEffect(() => {
    if (app.runtime.phase === 'running') ran.current = true;
    else if (!active && ran.current) {
      ran.current = false;
      setSetupFailed(false);
      setSetupKey((key) => key + 1);
    }
  }, [app.runtime.phase, active]);

  return (
    <>
      {active && <Running />}
      <div style={{ display: active ? 'none' : 'grid', gap: 24 }}>
        {profiles.length > 0 && <Recent profiles={profiles} onStart={startProfile} />}
        <ErrorNotice
          code={
            startError ??
            (app.runtime.phase === 'faulted' && !setupFailed ? app.runtime.errorCode ?? 'engine.runtime.faulted' : null)
          }
        />
        <Setup key={setupKey} onStarted={loadProfiles} onStartFailed={setSetupFailed} />
      </div>
    </>
  );
}

function Recent({ profiles, onStart }: { profiles: ProfileSummary[]; onStart: (id: string) => void }) {
  const t = useT();
  const { languages } = useApp();
  const name = (code: string) =>
    [...languages.source, ...languages.target].find((l) => l.code === code)?.name ?? code;
  return (
    <section className="recent" aria-labelledby="recent-title">
      <div className="section-title" id="recent-title">
        {t('recent.title')}
      </div>
      <div className="recent-row">
        {profiles.map((profile) => (
          <div className="card recent-card" key={profile.id}>
            <div className="meta">
              <div className="name">{profile.name}</div>
              {profile.targetAvailable ? (
                <>
                  <div className="subtle line">
                    {name(profile.sourceLanguage)} → {name(profile.targetLanguage)}
                  </div>
                  <div className="subtle line">{t('recent.areas', { count: profile.regionCount })}</div>
                </>
              ) : (
                <div className="subtle line">{t('recent.notOpen')}</div>
              )}
            </div>
            <button
              className="btn btn-primary btn-small"
              disabled={!profile.targetAvailable}
              onClick={() => onStart(profile.id)}
              aria-label={`${t('recent.start')} ${profile.name}`}
            >
              {Icon.play}
              {t('recent.start')}
            </button>
          </div>
        ))}
      </div>
    </section>
  );
}

function Setup({ onStarted, onStartFailed }: { onStarted: () => void; onStartFailed: (failed: boolean) => void }) {
  const t = useT();
  const app = useApp();
  const [step, setStep] = useState<Step>(1);
  const [target, setTarget] = useState<CaptureTarget | null>(null);
  const [mode, setMode] = useState<'whole' | 'draw'>('whole');
  const [rects, setRects] = useState<NormalizedRect[]>([]);
  const [triggerMode, setTriggerMode] = useState<TriggerMode>('continuous');

  const canNext2 = mode === 'whole' || rects.length > 0;
  const steps: { n: Step; label: string; enabled: boolean }[] = [
    { n: 1, label: t('step1.title'), enabled: true },
    { n: 2, label: t('step2.title'), enabled: target !== null },
    { n: 3, label: t('step3.title'), enabled: target !== null && canNext2 },
  ];

  return (
    <section>
      <ol className="stepper" aria-label={t('step', { n: step })}>
        {steps.map((s) => (
          <li key={s.n}>
            <button
              aria-current={s.n === step ? 'step' : undefined}
              className={s.n < step ? 'done' : ''}
              disabled={!s.enabled}
              onClick={() => setStep(s.n)}
            >
              <span className="num">{s.n < step ? Icon.check : s.n}</span>
              <span className="label">{s.label}</span>
            </button>
          </li>
        ))}
      </ol>
      <div className="card panel">
        {step === 1 && (
          <StepTarget
            selected={target}
            onSelect={(next) => {
              if (next.id !== target?.id) {
                setRects([]);
                setMode('whole');
              }
              setTarget(next);
            }}
            onNext={() => setStep(2)}
          />
        )}
        {step === 2 && target && (
          <StepArea
            target={target}
            mode={mode}
            setMode={setMode}
            rects={rects}
            setRects={setRects}
            triggerMode={triggerMode}
            setTriggerMode={setTriggerMode}
            gesture={app.settings.hotkeys.find((h) => h.action === 'ManualOcr' && h.enabled)?.gesture ?? null}
            onBack={() => setStep(1)}
            onNext={() => setStep(3)}
            canNext={canNext2}
          />
        )}
        {step === 3 && target && (
          <StepStart
            target={target}
            regions={mode === 'whole' ? [WHOLE] : rects}
            triggerMode={triggerMode}
            onBack={() => setStep(2)}
            onStarted={onStarted}
            onStartFailed={onStartFailed}
          />
        )}
      </div>
    </section>
  );
}

function StepHead({ n, title, hint, aside }: { n: number; title: string; hint: string; aside?: ReactNode }) {
  const t = useT();
  return (
    <div className="panel-head">
      <div>
        <div className="subtle">{t('step', { n })}</div>
        <h1>{title}</h1>
        <p className="muted">{hint}</p>
      </div>
      {aside}
    </div>
  );
}

function StepTarget(props: { selected: CaptureTarget | null; onSelect: (t: CaptureTarget) => void; onNext: () => void }) {
  const t = useT();
  const [targets, setTargets] = useState<CaptureTarget[] | null>(null);
  const [query, setQuery] = useState('');
  const [error, setError] = useState<string | null>(null);
  // Thumbnails are taken once per window and taken again only after Refresh.
  const thumbnails = useRef(new Map<string, Promise<string | null>>());

  const load = useCallback(async () => {
    setError(null);
    setTargets(null);
    thumbnails.current = new Map();
    try {
      setTargets(await call('targets.list', {}));
    } catch (e) {
      setError(errorCode(e));
      setTargets([]);
    }
  }, []);
  useEffect(() => {
    void load();
  }, [load]);

  const shown = useMemo(() => {
    const q = query.trim().toLowerCase();
    const list = targets ?? [];
    const filtered = q
      ? list.filter((x) => x.name.toLowerCase().includes(q) || (x.processName ?? '').toLowerCase().includes(q))
      : list;
    // Windows first, displays last, uncapturable at the end of each group.
    return [...filtered].sort(
      (a, b) => Number(a.kind === 'display') - Number(b.kind === 'display') || Number(!a.capturable) - Number(!b.capturable),
    );
  }, [targets, query]);

  return (
    <>
      <StepHead n={1} title={t('step1.title')} hint={t('step1.hint')} />
      <div className="toolbar">
        <input
          className="input"
          type="search"
          placeholder={t('step1.search')}
          aria-label={t('step1.search')}
          value={query}
          onChange={(e) => setQuery(e.target.value)}
        />
        <button className="btn" onClick={load} disabled={targets === null}>
          {Icon.refresh}
          {t('refresh')}
        </button>
      </div>
      <ErrorNotice code={error} />
      {targets === null ? (
        <div className="empty">
          <Spinner />
        </div>
      ) : shown.length === 0 ? (
        <div className="empty">{query ? t('step1.noMatch', { q: query }) : t('step1.empty')}</div>
      ) : (
        <div className="target-grid" role="list">
          {shown.map((target) => {
            const selected = props.selected?.id === target.id;
            return (
              <button
                key={target.id}
                role="listitem"
                className="target"
                aria-pressed={selected}
                disabled={!target.capturable}
                onClick={() => props.onSelect(target)}
                onDoubleClick={() => {
                  props.onSelect(target);
                  props.onNext();
                }}
              >
                <TargetThumbnail target={target} cache={thumbnails.current} />
                <span className="name">{target.name}</span>
                <span className="detail">
                  {target.capturable
                    ? `${target.kind === 'display' ? t('step1.display') : target.processName ?? ''} · ${target.width}×${target.height}`
                    : t('step1.unavailable')}
                </span>
              </button>
            );
          })}
        </div>
      )}
      <div className="panel-foot">
        <span className="subtle">{props.selected ? `${t('step1.selected')}: ${props.selected.name}` : ''}</span>
        <button className="btn btn-primary btn-large" disabled={!props.selected} onClick={props.onNext}>
          {t('continue')}
        </button>
      </div>
    </>
  );
}

/** A live picture of the window, taken when the card first scrolls into view; the icon until then or if it fails. */
function TargetThumbnail({ target, cache }: { target: CaptureTarget; cache: Map<string, Promise<string | null>> }) {
  const ref = useRef<HTMLSpanElement>(null);
  const [url, setUrl] = useState<string | null>(null);
  useEffect(() => {
    setUrl(null);
    const element = ref.current;
    if (!target.capturable || !element) return;
    let alive = true;
    const observer = new IntersectionObserver((entries) => {
      if (!entries.some((e) => e.isIntersecting)) return;
      observer.disconnect();
      let pending = cache.get(target.id);
      if (!pending) {
        pending = call('targets.thumbnail', { targetId: target.id }).then(
          (snapshot) => snapshot.imageUrl,
          (e) => {
            console.info(`thumbnail skipped for ${target.id}: ${errorCode(e)}`);
            return null;
          },
        );
        cache.set(target.id, pending);
      }
      void pending.then((value) => alive && setUrl(value));
    });
    observer.observe(element);
    return () => {
      alive = false;
      observer.disconnect();
    };
  }, [target, cache]);
  return (
    <span className={url ? 'thumb' : 'icon'} ref={ref}>
      {url ? <img src={url} alt="" /> : target.kind === 'display' ? Icon.display : Icon.window}
    </span>
  );
}

function StepArea(props: {
  target: CaptureTarget;
  mode: 'whole' | 'draw';
  setMode: (m: 'whole' | 'draw') => void;
  rects: NormalizedRect[];
  setRects: (r: NormalizedRect[]) => void;
  triggerMode: TriggerMode;
  setTriggerMode: (m: TriggerMode) => void;
  gesture: string | null;
  onBack: () => void;
  onNext: () => void;
  canNext: boolean;
}) {
  const t = useT();
  const [snapshot, setSnapshot] = useState<Snapshot | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [selected, setSelected] = useState<number | null>(null);

  const load = useCallback(async () => {
    setError(null);
    setSnapshot(null);
    try {
      setSnapshot(await call('targets.snapshot', { targetId: props.target.id }));
    } catch (e) {
      setError(errorCode(e));
    }
  }, [props.target.id]);
  useEffect(() => {
    void load();
  }, [load]);

  return (
    <>
      <StepHead
        n={2}
        title={t('step2.title')}
        hint={t('step2.hint')}
        aside={
          <div className="segmented" role="group" aria-label={t('step2.title')}>
            <button aria-pressed={props.mode === 'whole'} onClick={() => props.setMode('whole')}>
              {t('step2.whole')}
            </button>
            <button aria-pressed={props.mode === 'draw'} onClick={() => props.setMode('draw')}>
              {t('step2.draw')}
            </button>
          </div>
        }
      />
      <div className="region-layout">
        <div>
          {snapshot ? (
            props.mode === 'draw' ? (
              <RegionEditor
                imageUrl={snapshot.imageUrl}
                rects={props.rects}
                onChange={props.setRects}
                selected={selected}
                onSelect={setSelected}
              />
            ) : (
              <div className="stage">
                <img src={snapshot.imageUrl} alt="" />
                <div className="whole" />
              </div>
            )
          ) : (
            <div className="stage">
              <div className="placeholder">{error ? null : <Spinner />}</div>
            </div>
          )}
          {error && (
            <div style={{ marginTop: 12, display: 'grid', gap: 8, justifyItems: 'start' }}>
              <div className="notice warn" role="alert">
                {t('step2.snapshotFailed')}
              </div>
              <button className="btn btn-small" onClick={load}>
                {t('retry')}
              </button>
            </div>
          )}
        </div>
        <div className="region-side">
          {props.mode === 'draw' && (
            <>
              <p className="subtle">{t('step2.drawHint')}</p>
              {props.rects.length > 0 ? (
                <AreaList
                  rects={props.rects}
                  selected={selected}
                  onSelect={setSelected}
                  onRemove={(i) => {
                    props.setRects(props.rects.filter((_, j) => j !== i));
                    setSelected(null);
                  }}
                />
              ) : (
                <div className="notice">{t('step2.noAreas')}</div>
              )}
            </>
          )}
          <div className="toggle-card">
            <Check
              checked={props.triggerMode === 'onHotkey'}
              onChange={(on) => props.setTriggerMode(on ? 'onHotkey' : 'continuous')}
              label={t('step2.onHotkey')}
              hint={props.gesture ? t('step2.onHotkeyHint', { gesture: props.gesture }) : t('step2.onHotkeyNoGesture')}
            />
          </div>
        </div>
      </div>
      <div className="panel-foot">
        <button className="btn btn-quiet" onClick={props.onBack}>
          ← {t('back')}
        </button>
        <button className="btn btn-primary btn-large" disabled={!props.canNext} onClick={props.onNext}>
          {t('continue')}
        </button>
      </div>
    </>
  );
}

const SERVICE_GROUPS = ['llm', 'mt', 'local'] as const;
/** Local packages run on this PC; services with a selectable model are LLMs; the rest are machine translation. */
const serviceGroup = (p: Provider): (typeof SERVICE_GROUPS)[number] =>
  p.kind === 'local' ? 'local' : p.canOverrideModel ? 'llm' : 'mt';

function StepStart(props: {
  target: CaptureTarget;
  regions: NormalizedRect[];
  triggerMode: TriggerMode;
  onBack: () => void;
  onStarted: () => void;
  onStartFailed: (failed: boolean) => void;
}) {
  const t = useT();
  const app = useApp();
  const { source, target: targets } = app.languages;
  // A retry after a failed start updates the profile the first attempt saved instead of adding another.
  const [savedProfileId, setSavedProfileId] = useState<string | null>(null);
  const [sourceLanguage, setSourceLanguage] = useState(
    source.some((l) => l.code === 'auto') ? 'auto' : source[0]?.code ?? 'auto',
  );
  const [targetLanguage, setTargetLanguage] = useState(app.settings.uiLanguage === 'zh-CN' ? 'zh-Hans' : 'en');
  const [providers, setProviders] = useState<Provider[] | null>(null);
  const [providerId, setProviderId] = useState<string | null>(null);
  const [choosing, setChoosing] = useState(false);
  const [adding, setAdding] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    (async () => {
      try {
        // Translation services only (OCR engines are managed under Advanced), ready ones first.
        const list = (await call('providers.list', {}))
          .filter((p) => p.translation)
          .sort((a, b) => Number(b.ready) - Number(a.ready));
        setProviders(list);
        const ready = list.find((p) => p.ready);
        setProviderId(ready?.id ?? list.find((p) => p.selectable)?.id ?? null);
        setChoosing(!ready);
      } catch (e) {
        setError(errorCode(e));
        setProviders([]);
      }
    })();
  }, []);

  const provider = providers?.find((p) => p.id === providerId) ?? null;
  const replaceProvider = (next: Provider) =>
    setProviders((list) => list?.map((p) => (p.id === next.id ? next : p)) ?? null);

  const start = async () => {
    if (!provider) return;
    setBusy(true);
    setError(null);
    props.onStartFailed(false);
    try {
      const { profileId } = await call('profiles.saveQuick', {
        profileId: savedProfileId,
        name: props.target.name,
        targetId: props.target.id,
        regions: props.regions,
        providerId: provider.id,
        sourceLanguage,
        targetLanguage,
        triggerMode: props.triggerMode,
      });
      setSavedProfileId(profileId);
      props.onStarted();
      app.setRuntime(await call('runtime.start', { profileId }));
    } catch (e) {
      setError(errorCode(e));
      props.onStartFailed(true);
    } finally {
      setBusy(false);
    }
  };

  return (
    <>
      <StepHead n={3} title={t('step3.title')} hint={props.target.name} />
      <div className="form-grid">
        <Field label={t('step3.from')}>
          {(id) => (
            <select id={id} className="select" value={sourceLanguage} onChange={(e) => setSourceLanguage(e.target.value)}>
              {source.map((l) => (
                <option key={l.code} value={l.code}>
                  {l.name}
                </option>
              ))}
            </select>
          )}
        </Field>
        <Field label={t('step3.to')}>
          {(id) => (
            <select id={id} className="select" value={targetLanguage} onChange={(e) => setTargetLanguage(e.target.value)}>
              {targets.map((l) => (
                <option key={l.code} value={l.code}>
                  {l.name}
                </option>
              ))}
            </select>
          )}
        </Field>
      </div>

      <div className="service-box" aria-labelledby="service-title">
        <div className="service-ready">
          <h3 id="service-title">{t('step3.service')}</h3>
          {!choosing && provider && (
            <button className="btn btn-quiet btn-small" onClick={() => setChoosing(true)}>
              {t('change')}
            </button>
          )}
        </div>
        {providers === null ? (
          <Spinner />
        ) : choosing ? (
          <>
            {!providers.some((p) => p.ready) && <p className="muted">{t('step3.serviceSetupHint')}</p>}
            {SERVICE_GROUPS.map((group) => {
              // Ready first within the group, including services added or set up on this page.
              const members = providers
                .filter((p) => serviceGroup(p) === group)
                .sort((a, b) => Number(b.ready) - Number(a.ready));
              if (members.length === 0) return null;
              return (
                <div key={group} className="service-group">
                  <div className="subtle" id={`service-group-${group}`}>
                    {t(`step3.group.${group}`)}
                  </div>
                  <div className="service-options" role="group" aria-labelledby={`service-group-${group}`}>
                    {members.map((p) => (
                      <button
                        key={p.id}
                        className="service-option"
                        aria-pressed={p.id === providerId}
                        disabled={!p.selectable}
                        onClick={() => setProviderId(p.id)}
                        title={p.selectable ? undefined : t('step3.unavailable')}
                      >
                        <span>{p.name}</span>
                        {p.ready ? (
                          <span className="pill ok">{t('services.ready')}</span>
                        ) : !p.selectable ? (
                          <span className="pill no-dot">{t('services.unavailable')}</span>
                        ) : null}
                      </button>
                    ))}
                  </div>
                </div>
              );
            })}
            <div>
              <button className="btn btn-quiet btn-small" onClick={() => setAdding(true)}>
                {t('services.add')}
              </button>
            </div>
          </>
        ) : provider ? (
          <div className="row-actions" style={{ alignItems: 'center' }}>
            <strong>{provider.name}</strong>
            <span className="pill ok">{t('step3.serviceReady')}</span>
          </div>
        ) : null}
        {provider && (choosing || !provider.ready) && (
          <ServiceKey
            key={provider.id}
            provider={provider}
            sourceLanguage={sourceLanguage}
            targetLanguage={targetLanguage}
            onProvider={replaceProvider}
          />
        )}
      </div>
      {adding && (
        <AddCustomService
          onClose={() => setAdding(false)}
          onAdded={(added) => {
            setAdding(false);
            setProviders((list) => [...(list ?? []), added]);
            setProviderId(added.id);
          }}
        />
      )}

      <div style={{ marginTop: 16 }}>
        <ErrorNotice code={error} />
      </div>
      <div className="panel-foot">
        <button className="btn btn-quiet" onClick={props.onBack}>
          ← {t('back')}
        </button>
        <div className="row-actions" style={{ alignItems: 'center' }}>
          {provider && !provider.ready && <span className="subtle">{t('step3.notReady')}</span>}
          <button className="btn btn-primary btn-large" disabled={!provider?.ready || busy} onClick={start}>
            {busy ? <Spinner /> : Icon.play}
            {busy ? t('step3.starting') : error ? t('retry') : t('step3.start')}
          </button>
        </div>
      </div>
    </>
  );
}

function Running() {
  const t = useT();
  const app = useApp();
  const { runtime } = app;
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const act = async (action: () => Promise<unknown>) => {
    setBusy(true);
    setError(null);
    try {
      const result = await action();
      if (result && typeof result === 'object' && 'phase' in result) app.setRuntime(result as typeof runtime);
    } catch (e) {
      setError(errorCode(e));
    } finally {
      setBusy(false);
    }
  };

  const transitioning = runtime.phase !== 'running';
  const closed = runtime.targetClosed;
  const idle = transitioning || closed;
  return (
    <section className="card running" data-testid="running-panel" aria-live="polite">
      <div className={`pulse ${runtime.paused || idle ? 'paused' : ''}`}>
        {runtime.paused || closed ? Icon.pause : transitioning ? <Spinner /> : Icon.translate}
      </div>
      <div style={{ display: 'grid', gap: 8 }}>
        <h1>{t(closed ? 'running.closedTitle' : 'running.title', { name: runtime.profileName ?? '' })}</h1>
        <p className="muted hint">{t(closed ? 'running.closedHint' : 'running.hint')}</p>
      </div>
      <div className="actions">
        <button
          className="btn"
          disabled={busy || idle}
          onClick={() => act(() => call('runtime.setPaused', { paused: !runtime.paused }))}
        >
          {runtime.paused ? t('running.resume') : t('running.pause')}
        </button>
        <button
          className="btn"
          disabled={busy || idle}
          onClick={() => act(() => call('runtime.setOverlayVisible', { visible: !runtime.overlayVisible }))}
        >
          {runtime.overlayVisible ? t('running.hideOverlay') : t('running.showOverlay')}
        </button>
        <button
          className="btn"
          disabled={busy || idle}
          title={t('running.translateNowHint')}
          onClick={() => act(() => call('runtime.translateNow', {}))}
        >
          {t('running.translateNow')}
        </button>
        <button
          className="btn btn-danger"
          disabled={busy || runtime.phase === 'stopping'}
          onClick={() => act(() => call('runtime.stop', {}))}
        >
          {t('running.stop')}
        </button>
      </div>
      <p className="subtle hint">{t('running.translateNowHint')}</p>
      <ErrorNotice code={error ?? runtime.errorCode} />
    </section>
  );
}
