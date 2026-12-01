import { useEffect, useState } from 'react';
import { call, errorCode, on } from '../bridge/client';
import type { Hotkey, HotkeyAction, HotkeyScope, HotkeyTarget, Settings, UpdateState } from '../bridge/protocol';
import { useT, type MessageKey } from '../i18n';
import { useApp } from '../state';
import { Check, ErrorNotice, Field, Spinner } from '../ui';

// Core forces every other action to act on all running games.
const scopedActions: readonly HotkeyAction[] = ['ToggleOverlay', 'PauseAll', 'ManualOcr'];
const scopes: readonly HotkeyScope[] = ['allRunningTargets', 'foregroundMatchingTarget', 'specificTargetGroup'];
const sameTarget = (a: HotkeyTarget, b: { profileId: string; profileTargetId: string }) =>
  a.profileId === b.profileId && a.profileTargetId === b.profileTargetId;

export function SettingsSection() {
  const t = useT();
  const app = useApp();
  const [hotkeys, setHotkeys] = useState<Hotkey[]>(app.settings.hotkeys);
  const [error, setError] = useState<string | null>(null);
  const [savedHotkeys, setSavedHotkeys] = useState(false);
  const [targets, setTargets] = useState<HotkeyTarget[]>([]);
  useEffect(() => {
    call('hotkeys.targets', {})
      .then(setTargets)
      .catch((e) => setError(errorCode(e)));
  }, []);

  const apply = async (patch: Partial<Settings>) => {
    setError(null);
    try {
      await app.updateSettings(patch);
      return true;
    } catch (e) {
      setError(errorCode(e));
      return false;
    }
  };
  const s = app.settings;

  return (
    <>
      <ErrorNotice code={error} />
      <section className="card adv-section" aria-labelledby="appearance">
        <h2 id="appearance">{t('settings.appearance')}</h2>
        <div className="form-grid">
          <Field label={t('settings.theme')}>
            {(id) => (
              <select id={id} className="select" value={s.theme} onChange={(e) => apply({ theme: e.target.value as Settings['theme'] })}>
                {(['system', 'light', 'dark'] as const).map((v) => (
                  <option key={v} value={v}>
                    {t(`settings.theme.${v}`)}
                  </option>
                ))}
              </select>
            )}
          </Field>
          <Field label={t('settings.language')}>
            {(id) => (
              <select
                id={id}
                className="select"
                value={s.uiLanguage}
                onChange={(e) => apply({ uiLanguage: e.target.value as Settings['uiLanguage'] })}
              >
                <option value="en-US">English</option>
                <option value="zh-CN">简体中文</option>
              </select>
            )}
          </Field>
        </div>
      </section>

      <section className="card adv-section" aria-labelledby="behavior">
        <h2 id="behavior">{t('settings.behavior')}</h2>
        <Check checked={s.checkUpdatesOnStartup} onChange={(v) => apply({ checkUpdatesOnStartup: v })} label={t('settings.checkUpdates')} />
        <Check checked={s.closeToTray} onChange={(v) => apply({ closeToTray: v })} label={t('settings.closeToTray')} />
        <Check checked={s.strictOffline} onChange={(v) => apply({ strictOffline: v })} label={t('settings.strictOffline')} />
        <div style={{ maxWidth: 280 }}>
          <Field label={t('settings.retention')}>
            {(id) => (
              <select
                id={id}
                className="select"
                value={s.historyRetention}
                onChange={(e) => apply({ historyRetention: e.target.value as Settings['historyRetention'] })}
              >
                {(['off', 'days30', 'days90'] as const).map((v) => (
                  <option key={v} value={v}>
                    {t(`settings.retention.${v}`)}
                  </option>
                ))}
              </select>
            )}
          </Field>
        </div>
      </section>

      <section className="card adv-section" aria-labelledby="hotkeys">
        <div>
          <h2 id="hotkeys">{t('settings.hotkeys')}</h2>
          <p className="subtle" style={{ marginTop: 4 }}>
            {t('settings.hotkeysHint')}
          </p>
        </div>
        <table className="table">
          <tbody>
            {hotkeys.map((hotkey, i) => {
              const label = t(`hotkey.${hotkey.action}` as MessageKey);
              const set = (patch: Partial<Hotkey>) => {
                setSavedHotkeys(false);
                setHotkeys(hotkeys.map((h, j) => (j === i ? { ...h, ...patch } : h)));
              };
              return (
                <tr key={hotkey.action}>
                  <td style={{ width: '30%' }}>{label}</td>
                  <td>
                    <input
                      className="input"
                      aria-label={label}
                      value={hotkey.gesture}
                      spellCheck={false}
                      onChange={(e) => set({ gesture: e.target.value })}
                    />
                  </td>
                  <td>
                    {scopedActions.includes(hotkey.action) && (
                      <div style={{ display: 'grid', gap: 8 }}>
                        <select
                          className="select"
                          aria-label={`${label} · ${t('hotkey.scope')}`}
                          value={hotkey.scope}
                          onChange={(e) => set({ scope: e.target.value as HotkeyScope })}
                        >
                          {scopes.map((scope) => (
                            <option key={scope} value={scope}>
                              {t(`hotkey.scope.${scope}`)}
                            </option>
                          ))}
                        </select>
                        {hotkey.scope === 'specificTargetGroup' &&
                          (targets.length === 0 ? (
                            <span className="subtle">{t('hotkey.noTargets')}</span>
                          ) : (
                            targets.map((target) => (
                              <Check
                                key={`${target.profileId}/${target.profileTargetId}`}
                                checked={hotkey.targets.some((ref) => sameTarget(target, ref))}
                                onChange={(v) =>
                                  set({
                                    targets: v
                                      ? [...hotkey.targets, { profileId: target.profileId, profileTargetId: target.profileTargetId }]
                                      : hotkey.targets.filter((ref) => !sameTarget(target, ref)),
                                  })
                                }
                                label={target.profileName === target.targetName ? target.profileName : `${target.profileName} · ${target.targetName}`}
                              />
                            ))
                          ))}
                      </div>
                    )}
                  </td>
                  <td style={{ width: 1 }}>
                    <Check checked={hotkey.enabled} onChange={(v) => set({ enabled: v })} label={<span className="visually-hidden">{label}</span>} />
                  </td>
                </tr>
              );
            })}
          </tbody>
        </table>
        <div className="row-actions" style={{ justifyContent: 'flex-end', alignItems: 'center' }}>
          {savedHotkeys && <span className="pill ok">{t('saved')}</span>}
          <button
            className="btn btn-primary"
            onClick={async () => {
              setSavedHotkeys(await apply({ hotkeys }));
            }}
          >
            {t('save')}
          </button>
        </div>
      </section>
    </>
  );
}

export function AboutSection() {
  const t = useT();
  const app = useApp();
  const [update, setUpdate] = useState<UpdateState | null>(null);
  const [error, setError] = useState<string | null>(null);
  useEffect(() => {
    call('update.state', {}).then(setUpdate).catch((e) => setError(errorCode(e)));
    return on('update.state', setUpdate);
  }, []);

  const status = (u: UpdateState) => {
    switch (u.status) {
      case 'checking':
        return t('about.checking');
      case 'upToDate':
        return t('about.upToDate');
      case 'available':
      case 'downloading':
      case 'readyToInstall':
        return t('about.available', { v: u.availableVersion ?? '' });
      case 'disabledByOfflineMode':
        return t('about.offline');
      case 'failed':
        return t('about.failed', { code: u.errorCode ?? '' });
      default:
        return '';
    }
  };

  return (
    <section className="card adv-section">
      <h2>{t('appName')}</h2>
      <p className="muted">{t('about.version', { v: app.appVersion })}</p>
      <div className="row-actions" style={{ alignItems: 'center' }}>
        <button
          className="btn"
          disabled={update?.status === 'checking'}
          onClick={() => call('update.check', {}).then(setUpdate).catch((e) => setError(errorCode(e)))}
        >
          {update?.status === 'checking' && <Spinner />}
          {t('about.check')}
        </button>
        {update && <span className="muted" role="status">{status(update)}</span>}
      </div>
      <ErrorNotice code={error} />
    </section>
  );
}
