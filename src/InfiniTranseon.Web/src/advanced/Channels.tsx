import { useState } from 'react';
import { call, errorCode } from '../bridge/client';
import type { Channel, OcrTestResult, ProfileSettings, Provider, RegionSettings } from '../bridge/protocol';
import { useT } from '../i18n';
import { Check, ErrorNotice, Field, Spinner } from '../ui';

const inGroup = (channel: Channel, groupId: string) => channel.translationGroupId === groupId;

/** The area's "Service" shortcut is the first channel of the active group; keep the two in step. */
export function withChannels(region: RegionSettings, channels: Channel[], groupId: string): RegionSettings {
  const first = channels.find((c) => inGroup(c, groupId));
  return { ...region, channels, providerId: first?.providerId ?? region.providerId };
}

export function withService(region: RegionSettings, providerId: string, groupId: string): RegionSettings {
  const first = region.channels.find((c) => inGroup(c, groupId));
  return {
    ...region,
    providerId,
    channels: region.channels.map((c) => (c === first ? { ...c, providerId, label: c.label === c.providerId ? providerId : c.label } : c)),
  };
}

/** Translation groups: pick the active one, rename it, copy it into a new group, delete it. */
export function TranslationGroups(props: { draft: ProfileSettings; onChange: (next: Partial<ProfileSettings>) => void }) {
  const t = useT();
  const { draft } = props;
  const active = draft.translationGroups.find((g) => g.id === draft.activeTranslationGroupId) ?? draft.translationGroups[0];
  const mapRegions = (map: (region: RegionSettings) => RegionSettings) =>
    draft.targets.map((target) => ({ ...target, regions: target.regions.map(map) }));

  const addGroup = () => {
    const id = crypto.randomUUID();
    props.onChange({
      translationGroups: [...draft.translationGroups, { id, name: t('groups.newName', { n: draft.translationGroups.length + 1 }) }],
      activeTranslationGroupId: id,
      targets: mapRegions((region) => ({
        ...region,
        channels: [
          ...region.channels,
          ...region.channels
            .filter((c) => inGroup(c, active.id))
            .map((c) => ({ ...c, channelId: crypto.randomUUID(), translationGroupId: id })),
        ],
      })),
    });
  };
  const deleteGroup = () => {
    const remaining = draft.translationGroups.filter((g) => g.id !== active.id);
    props.onChange({
      translationGroups: remaining,
      activeTranslationGroupId: remaining[0].id,
      targets: mapRegions((region) =>
        withChannels(region, region.channels.filter((c) => !inGroup(c, active.id)), remaining[0].id),
      ),
    });
  };
  const select = (id: string) =>
    props.onChange({
      activeTranslationGroupId: id,
      targets: mapRegions((region) => withChannels(region, region.channels, id)),
    });

  return (
    <section className="card adv-section" aria-labelledby="groups-title">
      <div>
        <h2 id="groups-title">{t('groups.title')}</h2>
        <p className="subtle" style={{ marginTop: 4 }}>
          {t('groups.hint')}
        </p>
      </div>
      <div className="form-grid">
        <Field label={t('groups.active')}>
          {(id) => (
            <select id={id} className="select" value={active.id} onChange={(e) => select(e.target.value)}>
              {draft.translationGroups.map((g) => (
                <option key={g.id} value={g.id}>
                  {g.name}
                </option>
              ))}
            </select>
          )}
        </Field>
        <Field label={t('groups.name')}>
          {(id) => (
            <input
              id={id}
              className="input"
              value={active.name}
              onChange={(e) =>
                props.onChange({
                  translationGroups: draft.translationGroups.map((g) => (g.id === active.id ? { ...g, name: e.target.value } : g)),
                })
              }
            />
          )}
        </Field>
      </div>
      <div className="row-actions">
        <button className="btn btn-small" disabled={draft.translationGroups.length >= 16} onClick={addGroup}>
          {t('groups.add')}
        </button>
        <button className="btn btn-small btn-quiet btn-danger" disabled={draft.translationGroups.length <= 1} onClick={deleteGroup}>
          {t('groups.delete')}
        </button>
      </div>
    </section>
  );
}

function ProviderSelect(props: {
  id: string;
  value: string;
  providers: Provider[];
  allowNone?: boolean;
  onChange: (value: string) => void;
}) {
  const t = useT();
  return (
    <select id={props.id} className="select" value={props.value} onChange={(e) => props.onChange(e.target.value)}>
      {props.allowNone && <option value="">{t('channels.none')}</option>}
      {props.value && !props.providers.some((p) => p.id === props.value) && <option value={props.value}>{props.value}</option>}
      {props.providers.map((p) => (
        <option key={p.id} value={p.id}>
          {p.name}
        </option>
      ))}
    </select>
  );
}

/** Channels of the active group for one area: service, refinement, fallbacks, retries and context. */
export function ChannelList(props: {
  region: RegionSettings;
  groupId: string;
  providers: Provider[];
  onChange: (region: RegionSettings) => void;
}) {
  const t = useT();
  const { region, groupId, providers } = props;
  const translation = providers.filter((p) => p.translation && p.selectable);
  const refiners = translation.filter((p) => p.canOverrideModel);
  const shown = region.channels.filter((c) => inGroup(c, groupId));
  const set = (channel: Channel, patch: Partial<Channel>) =>
    props.onChange(withChannels(region, region.channels.map((c) => (c === channel ? { ...c, ...patch } : c)), groupId));
  const slot = (list: string[], index: number, value: string) => {
    const next = [list[0] ?? '', list[1] ?? ''];
    next[index] = value;
    return next.filter((id) => id);
  };
  const add = () => {
    const providerId = translation[0]?.id ?? region.providerId;
    props.onChange(
      withChannels(
        region,
        [
          ...region.channels,
          {
            channelId: crypto.randomUUID(),
            translationGroupId: groupId,
            providerId,
            label: providerId,
            enabled: true,
            refinementProviderIds: [],
            fallbackProviderIds: [],
            retryCount: 0,
            attemptTimeoutMs: 30000,
            includeGameContext: true,
            includeRecentContext: true,
            memoryCache: true,
            persistentCache: false,
          },
        ],
        groupId,
      ),
    );
  };

  return (
    <details className="toggle-card channels">
      <summary>
        {t('channels.title')} <span className="subtle">({shown.length})</span>
      </summary>
      <p className="subtle">{t('channels.hint')}</p>
      {shown.map((channel) => (
        <div className="channel" key={channel.channelId}>
          <div className="region-card-head">
            <input
              className="input"
              style={{ maxWidth: 220 }}
              aria-label={t('channels.label')}
              value={channel.label}
              onChange={(e) => set(channel, { label: e.target.value })}
            />
            <span style={{ flex: 1 }} />
            <Check checked={channel.enabled} onChange={(v) => set(channel, { enabled: v })} label={t('region.enabled')} />
            <button
              className="btn btn-small btn-quiet btn-danger"
              onClick={() => props.onChange(withChannels(region, region.channels.filter((c) => c !== channel), groupId))}
            >
              {t('channels.remove')}
            </button>
          </div>
          <div className="grid-3">
            <Field label={t('channels.service')}>
              {(id) => (
                <ProviderSelect id={id} value={channel.providerId} providers={translation} onChange={(v) => set(channel, { providerId: v })} />
              )}
            </Field>
            {[0, 1].map((i) => (
              <Field key={`r${i}`} label={t('channels.refine', { n: i + 1 })}>
                {(id) => (
                  <ProviderSelect
                    id={id}
                    allowNone
                    value={channel.refinementProviderIds[i] ?? ''}
                    providers={refiners}
                    onChange={(v) => set(channel, { refinementProviderIds: slot(channel.refinementProviderIds, i, v) })}
                  />
                )}
              </Field>
            ))}
            {[0, 1].map((i) => (
              <Field key={`f${i}`} label={t('channels.fallback', { n: i + 1 })}>
                {(id) => (
                  <ProviderSelect
                    id={id}
                    allowNone
                    value={channel.fallbackProviderIds[i] ?? ''}
                    providers={translation.filter((p) => p.id !== channel.providerId)}
                    onChange={(v) => set(channel, { fallbackProviderIds: slot(channel.fallbackProviderIds, i, v) })}
                  />
                )}
              </Field>
            ))}
            <Field label={t('channels.retries')}>
              {(id) => (
                <input
                  id={id}
                  className="input"
                  type="number"
                  min={0}
                  max={5}
                  value={channel.retryCount}
                  onChange={(e) => set(channel, { retryCount: Number(e.target.value) })}
                />
              )}
            </Field>
            <Field label={t('channels.timeout')}>
              {(id) => (
                <input
                  id={id}
                  className="input"
                  type="number"
                  min={1}
                  max={120}
                  value={channel.attemptTimeoutMs / 1000}
                  onChange={(e) => set(channel, { attemptTimeoutMs: Math.round(Number(e.target.value) * 1000) })}
                />
              )}
            </Field>
          </div>
          <div className="check-grid">
            <Check checked={channel.includeGameContext} onChange={(v) => set(channel, { includeGameContext: v })} label={t('channels.gameContext')} />
            <Check checked={channel.includeRecentContext} onChange={(v) => set(channel, { includeRecentContext: v })} label={t('channels.recentContext')} />
            <Check checked={channel.memoryCache} onChange={(v) => set(channel, { memoryCache: v })} label={t('channels.memoryCache')} />
            <Check checked={channel.persistentCache} onChange={(v) => set(channel, { persistentCache: v })} label={t('channels.persistentCache')} />
          </div>
        </div>
      ))}
      <div>
        <button className="btn btn-small" onClick={add}>
          {t('channels.add')}
        </button>
      </div>
    </details>
  );
}

/** Reads the area once on a still frame of the open game window and shows the text. */
export function OcrTest(props: { liveTargetId: string | null; region: RegionSettings; sourceLanguage: string }) {
  const t = useT();
  const [result, setResult] = useState<OcrTestResult | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const run = async () => {
    if (!props.liveTargetId) return;
    setBusy(true);
    setError(null);
    setResult(null);
    try {
      const { x, y, width, height } = props.region;
      setResult(
        await call('ocr.test', { targetId: props.liveTargetId, region: { x, y, width, height }, sourceLanguage: props.sourceLanguage }),
      );
    } catch (e) {
      setError(errorCode(e));
    } finally {
      setBusy(false);
    }
  };
  return (
    <div style={{ display: 'grid', gap: 8 }}>
      <div className="row-actions" style={{ alignItems: 'center' }}>
        <button className="btn btn-small" disabled={!props.liveTargetId || busy} onClick={run}>
          {busy && <Spinner />}
          {busy ? t('ocr.testing') : t('ocr.test')}
        </button>
        {!props.liveTargetId && <span className="subtle">{t('ocr.notOpen')}</span>}
      </div>
      {result && (
        <div className="notice" role="status" data-testid="ocr-result" style={{ display: 'grid', gap: 4 }}>
          <div className="subtle">{t('ocr.result', { ms: Math.round(result.latencyMs) })}</div>
          <div className="ocr-text">{result.text.trim() || t('ocr.empty')}</div>
          {props.sourceLanguage === 'auto' && result.engineLanguage && (
            <div className="subtle">{t('ocr.engine', { language: result.engineLanguage })}</div>
          )}
        </div>
      )}
      <ErrorNotice code={error} />
    </div>
  );
}
