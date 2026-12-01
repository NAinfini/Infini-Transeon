import { useEffect, useState } from 'react';
import { call, errorCode } from '../bridge/client';
import type { ProfileSettings, ProfileSummary, Provider, RegionSettings, Voice } from '../bridge/protocol';
import { useT, type MessageKey } from '../i18n';
import { useApp } from '../state';
import { Check, ErrorNotice, Field, Modal, Spinner } from '../ui';
import { ChannelList, OcrTest, TranslationGroups, withService } from './Channels';
import { useProfiles } from './useProfiles';

export function ProfilePicker(props: {
  profiles: ProfileSummary[];
  selected: string | null;
  onSelect: (id: string) => void;
}) {
  const t = useT();
  return (
    <div style={{ maxWidth: 360 }}>
      <Field label={t('adv.pickProfile')}>
        {(id) => (
          <select id={id} className="select" value={props.selected ?? ''} onChange={(e) => props.onSelect(e.target.value)}>
            {props.profiles.map((p) => (
              <option key={p.id} value={p.id}>
                {p.name}
              </option>
            ))}
          </select>
        )}
      </Field>
    </div>
  );
}

export function ProfilesSection() {
  const t = useT();
  const { profiles, selected, setSelected, reload, error } = useProfiles();
  const [importError, setImportError] = useState<string | null>(null);
  const [imported, setImported] = useState(false);
  if (profiles === null) return <Spinner />;
  const importProfile = async () => {
    setImportError(null);
    setImported(false);
    try {
      const { profileId } = await call('profiles.import', {});
      if (!profileId) return;
      await reload();
      setSelected(profileId);
      setImported(true);
    } catch (e) {
      setImportError(errorCode(e));
    }
  };
  const summary = profiles.find((p) => p.id === selected);
  return (
    <>
      <div className="row-actions" style={{ alignItems: 'flex-end', justifyContent: 'space-between' }}>
        {profiles.length > 0 ? <ProfilePicker profiles={profiles} selected={selected} onSelect={setSelected} /> : <span />}
        <div className="row-actions" style={{ alignItems: 'center' }}>
          {imported && <span className="pill ok">{t('profile.imported')}</span>}
          <button className="btn btn-small" onClick={importProfile}>
            {t('profile.import')}
          </button>
        </div>
      </div>
      <ErrorNotice code={importError} />
      {profiles.length === 0 && (
        <div className="card adv-section">
          <ErrorNotice code={error} />
          <p className="muted">{t('adv.noProfiles')}</p>
        </div>
      )}
      {selected && (
        <ProfileEditor
          key={selected}
          profileId={selected}
          liveTargetId={summary?.liveTargetId ?? null}
          onDeleted={reload}
          onSaved={reload}
        />
      )}
    </>
  );
}

// Only the Core values the page offers; any other stored value is shown raw and kept unchanged.
const overlayModes = ['Replace', 'TranslucentOrBlurred', 'NoCover'] as const;
const backgroundModes = ['Restore', 'Translucent', 'Solid'] as const;

/** A raw stored value the page does not offer stays selectable so it round-trips unchanged. */
function KnownOrRawOptions(props: { known: readonly string[]; value: string; label: (value: string) => string }) {
  return (
    <>
      {!props.known.includes(props.value) && <option value={props.value}>{props.value}</option>}
      {props.known.map((v) => (
        <option key={v} value={v}>
          {props.label(v)}
        </option>
      ))}
    </>
  );
}

function ColourField(props: { label: string; value: string | null; fallback: string; onChange: (value: string | null) => void }) {
  const t = useT();
  return (
    <Field label={props.label}>
      {(id) => (
        <div className="row-actions" style={{ alignItems: 'center', flexWrap: 'nowrap' }}>
          <input
            id={id}
            type="color"
            className="colour"
            value={props.value ?? props.fallback}
            onChange={(e) => props.onChange(e.target.value)}
          />
          {props.value === null ? (
            <span className="subtle">{t('overlay.automatic')}</span>
          ) : (
            <button type="button" className="btn btn-quiet btn-small" onClick={() => props.onChange(null)}>
              {t('overlay.useAutomatic')}
            </button>
          )}
        </div>
      )}
    </Field>
  );
}

function OverlayAppearance({ region, onChange }: { region: RegionSettings; onChange: (next: Partial<RegionSettings>) => void }) {
  const t = useT();
  const replace = region.overlayMode === 'Replace';
  const restore = replace && region.backgroundMode === 'Restore';
  return (
    <div className="toggle-card" style={{ display: 'grid', gap: 16 }}>
      <div className="form-grid">
        <Field label={t('region.overlay')}>
          {(id) => (
            <select id={id} className="select" value={region.overlayMode} onChange={(e) => onChange({ overlayMode: e.target.value })}>
              <KnownOrRawOptions
                known={overlayModes}
                value={region.overlayMode}
                label={(v) => t(`region.overlay.${v}` as MessageKey)}
              />
            </select>
          )}
        </Field>
        {replace && (
          <Field label={t('overlay.background')}>
            {(id) => (
              <select
                id={id}
                className="select"
                value={region.backgroundMode}
                onChange={(e) => onChange({ backgroundMode: e.target.value })}
              >
                <KnownOrRawOptions
                  known={backgroundModes}
                  value={region.backgroundMode}
                  label={(v) => t(`overlay.background.${v}` as MessageKey)}
                />
              </select>
            )}
          </Field>
        )}
      </div>
      {replace && region.backgroundMode === 'Translucent' && (
        <Field label={t('overlay.blur', { value: region.blurRadius })}>
          {(id) => (
            <input
              id={id}
              type="range"
              className="range"
              min={0}
              max={32}
              step={1}
              value={region.blurRadius}
              onChange={(e) => onChange({ blurRadius: Number(e.target.value) })}
            />
          )}
        </Field>
      )}
      {replace && region.backgroundMode === 'Solid' && (
        <div className="form-grid">
          <ColourField
            label={t('overlay.backgroundColour')}
            value={region.backgroundColor}
            fallback="#101218"
            onChange={(v) => onChange({ backgroundColor: v })}
          />
          <Field label={t('overlay.opacity', { value: Math.round(region.opacity * 100) })}>
            {(id) => (
              <input
                id={id}
                type="range"
                className="range"
                min={0.1}
                max={1}
                step={0.05}
                value={region.opacity}
                onChange={(e) => onChange({ opacity: Number(e.target.value) })}
              />
            )}
          </Field>
        </div>
      )}
      {restore ? (
        <p className="subtle">{t('overlay.restoreHint')}</p>
      ) : (
        <div className="grid-3">
          <ColourField
            label={t('overlay.outlineColour')}
            value={region.outlineColor}
            fallback="#000000"
            onChange={(v) => onChange({ outlineColor: v })}
          />
          <Field label={t('overlay.outlineWidth')}>
            {(id) => (
              <input
                id={id}
                className="input"
                type="number"
                min={0}
                max={8}
                step={0.5}
                value={region.outlineWidth}
                onChange={(e) => onChange({ outlineWidth: Number(e.target.value) })}
              />
            )}
          </Field>
          <Field label={t('overlay.fontSize')}>
            {(id) => (
              <input
                id={id}
                className="input"
                type="number"
                min={8}
                max={96}
                value={region.preferredFontSize}
                onChange={(e) => onChange({ preferredFontSize: Number(e.target.value) })}
              />
            )}
          </Field>
        </div>
      )}
    </div>
  );
}

function ProfileEditor(props: { profileId: string; liveTargetId: string | null; onDeleted: () => void; onSaved: () => void }) {
  const t = useT();
  const app = useApp();
  const [draft, setDraft] = useState<ProfileSettings | null>(null);
  const [providers, setProviders] = useState<Provider[]>([]);
  const [voices, setVoices] = useState<Voice[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [saved, setSaved] = useState(false);
  const [busy, setBusy] = useState(false);
  const [confirmDelete, setConfirmDelete] = useState(false);
  const [consent, setConsent] = useState<{ targetIndex: number; regionIndex: number } | null>(null);
  const [exported, setExported] = useState(false);

  useEffect(() => {
    (async () => {
      try {
        const [profile, providerList, voiceList] = await Promise.all([
          call('profiles.get', { profileId: props.profileId }),
          call('providers.list', {}),
          call('speech.voices', {}).catch(() => [] as Voice[]),
        ]);
        setDraft(profile);
        setProviders(providerList);
        setVoices(voiceList);
      } catch (e) {
        setError(errorCode(e));
      }
    })();
  }, [props.profileId]);

  if (!draft) return error ? <ErrorNotice code={error} /> : <Spinner />;

  const patch = (next: Partial<ProfileSettings>) => {
    setSaved(false);
    setDraft({ ...draft, ...next });
  };
  const patchRegion = (ti: number, ri: number, next: Partial<RegionSettings>) =>
    patch({
      targets: draft.targets.map((target, i) =>
        i !== ti ? target : { ...target, regions: target.regions.map((r, j) => (j === ri ? { ...r, ...next } : r)) },
      ),
    });

  const translationProviders = providers.filter((p) => p.translation && p.selectable);
  const visionProviders = providers.filter((p) => p.vision && p.selectable);
  const save = async () => {
    setBusy(true);
    setError(null);
    try {
      setDraft(await call('profiles.update', draft));
      setSaved(true);
      props.onSaved();
    } catch (e) {
      setError(errorCode(e));
    } finally {
      setBusy(false);
    }
  };
  const exportProfile = async () => {
    setError(null);
    setExported(false);
    try {
      setExported((await call('profiles.export', { profileId: draft.profileId })).saved);
    } catch (e) {
      setError(errorCode(e));
    }
  };
  const remove = async () => {
    setConfirmDelete(false);
    try {
      await call('profiles.delete', { profileId: draft.profileId });
      props.onDeleted();
    } catch (e) {
      setError(errorCode(e));
    }
  };

  const consentRegion = consent ? draft.targets[consent.targetIndex].regions[consent.regionIndex] : null;
  const consentProvider =
    visionProviders.find((p) => p.id === consentRegion?.visionFallbackProviderId) ?? visionProviders[0] ?? null;

  return (
    <>
      <section className="card adv-section" aria-labelledby="profile-general">
        <h2 id="profile-general">{draft.name}</h2>
        <div className="form-grid">
          <Field label={t('profile.name')}>
            {(id) => <input id={id} className="input" value={draft.name} onChange={(e) => patch({ name: e.target.value })} />}
          </Field>
          <Field label={t('profile.gameName')}>
            {(id) => <input id={id} className="input" value={draft.gameName} onChange={(e) => patch({ gameName: e.target.value })} />}
          </Field>
          <Field label={t('step3.from')}>
            {(id) => (
              <select id={id} className="select" value={draft.sourceLanguage} onChange={(e) => patch({ sourceLanguage: e.target.value })}>
                {app.languages.source.map((l) => (
                  <option key={l.code} value={l.code}>
                    {l.name}
                  </option>
                ))}
              </select>
            )}
          </Field>
          <Field label={t('step3.to')}>
            {(id) => (
              <select id={id} className="select" value={draft.targetLanguage} onChange={(e) => patch({ targetLanguage: e.target.value })}>
                {app.languages.target.map((l) => (
                  <option key={l.code} value={l.code}>
                    {l.name}
                  </option>
                ))}
              </select>
            )}
          </Field>
        </div>
        <Field label={t('profile.gameDescription')}>
          {(id) => (
            <textarea id={id} className="input" value={draft.gameDescription} onChange={(e) => patch({ gameDescription: e.target.value })} />
          )}
        </Field>
        <div className="row-actions" style={{ alignItems: 'center' }}>
          <button className="btn btn-small" onClick={exportProfile}>
            {t('profile.export')}
          </button>
          {exported && <span className="pill ok">{t('profile.exported')}</span>}
          <span className="subtle">{t('profile.exportHint')}</span>
        </div>
        <div className="form-grid">
          <div style={{ display: 'grid', gap: 12 }}>
            <Check checked={draft.historyEnabled} onChange={(v) => patch({ historyEnabled: v })} label={t('profile.history')} />
            <Field label={t('profile.panelCount')}>
              {(id) => (
                <input
                  id={id}
                  className="input"
                  type="number"
                  min={1}
                  max={50}
                  value={draft.historyPanelEntryCount}
                  onChange={(e) => patch({ historyPanelEntryCount: Number(e.target.value) })}
                />
              )}
            </Field>
          </div>
          <div style={{ display: 'grid', gap: 12 }}>
            <Check checked={draft.speechEnabled} onChange={(v) => patch({ speechEnabled: v })} label={t('profile.speech')} />
            <Field label={t('profile.voice')}>
              {(id) => (
                <select
                  id={id}
                  className="select"
                  disabled={!draft.speechEnabled}
                  value={draft.speechVoiceId}
                  onChange={(e) => patch({ speechVoiceId: e.target.value })}
                >
                  <option value="">{t('profile.voiceDefault')}</option>
                  {voices.map((v) => (
                    <option key={v.id} value={v.id}>
                      {v.name} ({v.language})
                    </option>
                  ))}
                </select>
              )}
            </Field>
          </div>
        </div>
      </section>

      <TranslationGroups draft={draft} onChange={patch} />

      {draft.targets.map((target, ti) => (
        <section className="card adv-section" key={target.targetId} aria-label={target.name}>
          <h2>
            {t('profile.areas')} · <span className="muted">{target.name}</span>
          </h2>
          {target.regions.map((region, ri) => (
            <div className="region-card" key={region.regionId}>
              <div className="region-card-head">
                <input
                  className="input"
                  style={{ maxWidth: 260, fontWeight: 600 }}
                  aria-label={t('profile.name')}
                  value={region.name}
                  onChange={(e) => patchRegion(ti, ri, { name: e.target.value })}
                />
                <span className="subtle" style={{ flex: 1 }}>
                  {Math.round(region.width * 100)}% × {Math.round(region.height * 100)}%
                </span>
                <Check checked={region.enabled} onChange={(v) => patchRegion(ti, ri, { enabled: v })} label={t('region.enabled')} />
              </div>
              <div className="grid-3">
                <Field label={t('region.trigger')}>
                  {(id) => (
                    <select
                      id={id}
                      className="select"
                      value={region.triggerMode}
                      onChange={(e) => patchRegion(ti, ri, { triggerMode: e.target.value as RegionSettings['triggerMode'] })}
                    >
                      <option value="continuous">{t('region.trigger.continuous')}</option>
                      <option value="onHotkey">{t('region.trigger.onHotkey')}</option>
                    </select>
                  )}
                </Field>
                <Field label={t('region.priority')} hint={t('region.priorityHint')}>
                  {(id) => (
                    <select
                      id={id}
                      className="select"
                      value={region.priority}
                      onChange={(e) => patchRegion(ti, ri, { priority: Number(e.target.value) as RegionSettings['priority'] })}
                    >
                      {[0, 1, 2, 3].map((p) => (
                        <option key={p} value={p}>
                          P{p}
                        </option>
                      ))}
                    </select>
                  )}
                </Field>
                <Field label={t('region.interval')}>
                  {(id) => (
                    <input
                      id={id}
                      className="input"
                      type="number"
                      min={50}
                      step={50}
                      disabled={region.triggerMode === 'onHotkey'}
                      value={region.intervalMs}
                      onChange={(e) => patchRegion(ti, ri, { intervalMs: Number(e.target.value) })}
                    />
                  )}
                </Field>
                <Field label={t('region.provider')}>
                  {(id) => (
                    <select
                      id={id}
                      className="select"
                      value={region.providerId}
                      disabled={!region.translationEnabled}
                      onChange={(e) => patchRegion(ti, ri, withService(region, e.target.value, draft.activeTranslationGroupId))}
                    >
                      {!translationProviders.some((p) => p.id === region.providerId) && (
                        <option value={region.providerId}>{region.providerId || '—'}</option>
                      )}
                      {translationProviders.map((p) => (
                        <option key={p.id} value={p.id}>
                          {p.name}
                        </option>
                      ))}
                    </select>
                  )}
                </Field>
                <div style={{ display: 'grid', gap: 8, alignContent: 'end' }}>
                  <Check
                    checked={region.translationEnabled}
                    onChange={(v) => patchRegion(ti, ri, { translationEnabled: v })}
                    label={t('region.translate')}
                  />
                  <Check
                    checked={region.lockDegradation}
                    onChange={(v) => patchRegion(ti, ri, { lockDegradation: v })}
                    label={t('region.lock')}
                  />
                </div>
              </div>
              <ChannelList
                region={region}
                groupId={draft.activeTranslationGroupId}
                providers={providers}
                onChange={(next) => patchRegion(ti, ri, next)}
              />
              <OverlayAppearance region={region} onChange={(next) => patchRegion(ti, ri, next)} />
              <div className="toggle-card" style={{ display: 'grid', gap: 12 }}>
                <Check
                  checked={region.visionFallbackEnabled}
                  disabled={visionProviders.length === 0 && !region.visionFallbackEnabled}
                  onChange={(v) =>
                    v ? setConsent({ targetIndex: ti, regionIndex: ri }) : patchRegion(ti, ri, { visionFallbackEnabled: false })
                  }
                  label={t('region.vision')}
                  hint={visionProviders.length === 0 ? t('region.visionNone') : t('region.visionHint')}
                />
                {region.visionFallbackEnabled && (
                  <div className="form-grid">
                    <Field label={t('region.visionProvider')}>
                      {(id) => (
                        <select
                          id={id}
                          className="select"
                          value={region.visionFallbackProviderId}
                          onChange={(e) => patchRegion(ti, ri, { visionFallbackProviderId: e.target.value })}
                        >
                          <option value="">—</option>
                          {visionProviders.map((p) => (
                            <option key={p.id} value={p.id}>
                              {p.name}
                            </option>
                          ))}
                        </select>
                      )}
                    </Field>
                    <Field label={t('region.visionConfidence')}>
                      {(id) => (
                        <input
                          id={id}
                          className="input"
                          type="number"
                          min={0}
                          max={1}
                          step={0.05}
                          value={region.visionFallbackMinimumConfidence}
                          onChange={(e) => patchRegion(ti, ri, { visionFallbackMinimumConfidence: Number(e.target.value) })}
                        />
                      )}
                    </Field>
                  </div>
                )}
              </div>
              <OcrTest liveTargetId={props.liveTargetId} region={region} sourceLanguage={draft.sourceLanguage} />
            </div>
          ))}
        </section>
      ))}

      <ErrorNotice code={error} />
      <div className="row-actions" style={{ justifyContent: 'space-between' }}>
        <button className="btn btn-danger" onClick={() => setConfirmDelete(true)}>
          {t('delete')}
        </button>
        <div className="row-actions" style={{ alignItems: 'center' }}>
          {saved && <span className="pill ok">{t('saved')}</span>}
          <button className="btn btn-primary" onClick={save} disabled={busy}>
            {busy && <Spinner />}
            {t('save')}
          </button>
        </div>
      </div>

      <Modal
        open={confirmDelete}
        title={t('delete')}
        onClose={() => setConfirmDelete(false)}
        actions={
          <>
            <button className="btn" autoFocus onClick={() => setConfirmDelete(false)}>
              {t('cancel')}
            </button>
            <button className="btn btn-primary" onClick={remove}>
              {t('delete')}
            </button>
          </>
        }
      >
        <p className="muted">{t('profile.deleteConfirm', { name: draft.name })}</p>
      </Modal>

      <Modal
        open={consent !== null}
        title={t('vision.consentTitle', { provider: consentProvider?.name ?? '' })}
        onClose={() => setConsent(null)}
        actions={
          <>
            <button className="btn" autoFocus onClick={() => setConsent(null)}>
              {t('cancel')}
            </button>
            <button
              className="btn btn-primary"
              onClick={() => {
                if (consent)
                  patchRegion(consent.targetIndex, consent.regionIndex, {
                    visionFallbackEnabled: true,
                    visionFallbackProviderId: consentRegion?.visionFallbackProviderId || consentProvider?.id || '',
                  });
                setConsent(null);
              }}
            >
              {t('vision.accept')}
            </button>
          </>
        }
      >
        <p className="muted">{t('vision.consentBody')}</p>
        <div className="notice warn">{t('vision.costBody')}</div>
      </Modal>
    </>
  );
}
