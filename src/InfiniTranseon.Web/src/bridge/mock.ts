// In-page fake backend so the whole UI runs in a normal browser (npm run dev, Playwright).
// Every method in METHOD_NAMES is implemented with plausible in-memory data.
import type { Transport } from './client';
import {
  PROTOCOL_VERSION,
  type CaptureTarget,
  type Channel,
  type EventEnvelope,
  type EventName,
  type Events,
  type GlossaryView,
  type LocalModel,
  type Methods,
  type OcrPlan,
  type OcrTier,
  type MethodName,
  type ProfileSettings,
  type ProfileSummary,
  type Provider,
  type ResponseEnvelope,
  type RuntimeState,
  type Settings,
  type UpdateState,
} from './protocol';
import { drawFakeScene } from './mockScene';

type Handler<M extends MethodName> = (params: Methods[M]['params']) => Methods[M]['result'] | Promise<Methods[M]['result']>;

class MockError extends Error {
  constructor(readonly code: string) {
    super(code);
  }
}

const uuid = () => crypto.randomUUID();
const delay = (ms: number) => new Promise((r) => setTimeout(r, ms));
// Mirrors the host's ProviderEndpointRule: HTTPS, or HTTP to this PC when the service allows it.
const endpointAllowed = (url: string, allowLoopbackHttp: boolean) =>
  /^https:\/\/[^/?#]+/.test(url) ||
  (allowLoopbackHttp && /^http:\/\/(localhost|127(\.\d{1,3}){3}|\[::1\])(:\d+)?(\/[^?#]*)?$/i.test(url));

export function createMockTransport(): Transport {
  const query = new URLSearchParams(window.location.search);
  let listener: (m: ResponseEnvelope | EventEnvelope) => void = () => {};
  const emit = <E extends EventName>(event: E, data: Events[E]) =>
    setTimeout(() => listener({ v: PROTOCOL_VERSION, kind: 'event', event, data }), 0);

  const settings: Settings = {
    theme: (query.get('theme') as Settings['theme']) ?? 'system',
    uiLanguage: (query.get('lang') as Settings['uiLanguage']) ?? 'en-US',
    checkUpdatesOnStartup: true,
    closeToTray: true,
    strictOffline: false,
    historyRetention: 'days30',
    ocrBackend: 'automatic',
    hotkeys: (
      [
        ['ToggleOverlay', 'Ctrl+Alt+O', true],
        ['PauseAll', 'Ctrl+Alt+P', true],
        ['ManualOcr', 'Ctrl+Alt+T', true],
        ['DismissTranslation', 'Ctrl+Alt+D', true],
        ['ToggleHistoryPanel', 'Ctrl+Alt+H', true],
        ['ReplaySpeech', 'Ctrl+Alt+R', true],
        ['CycleTranslationGroup', 'Ctrl+Alt+G', false],
        ['EmergencyStop', 'Ctrl+Alt+Shift+X', true],
      ] as const
    ).map(([action, gesture, enabled]) => ({ action, gesture, enabled, scope: 'allRunningTargets' as const, targets: [] })),
  };

  // The host orders windows largest first and leaves out its own, cloaked, tool and zero-area windows.
  const targets: CaptureTarget[] = [
    { id: uuid(), name: 'Elden Ring', kind: 'window', processName: 'eldenring', width: 2560, height: 1440, capturable: true, errorCode: null },
    { id: uuid(), name: 'Persona 5 Royal', kind: 'window', processName: 'P5R', width: 1920, height: 1080, capturable: true, errorCode: null },
    { id: uuid(), name: 'Final Fantasy XIV', kind: 'window', processName: 'ffxiv_dx11', width: 1920, height: 1080, capturable: false, errorCode: 'capture.target.protected' },
    { id: uuid(), name: 'Untitled - Notepad', kind: 'window', processName: 'notepad', width: 1280, height: 720, capturable: true, errorCode: null },
    { id: uuid(), name: 'Display 1 (primary)', kind: 'display', processName: null, width: 2560, height: 1440, capturable: true, errorCode: null },
  ];

  const service = (p: Partial<Provider> & Pick<Provider, 'id' | 'name'>): Provider => ({
    kind: 'cloud',
    ready: false,
    selectable: true,
    translation: true,
    vision: false,
    credentials: [{ referenceId: `${p.id}.apiKey`, name: 'API key', present: false }],
    requiresEndpoint: false,
    endpoint: null,
    defaultEndpoint: null,
    canOverrideEndpoint: false,
    model: null,
    defaultModel: null,
    canOverrideModel: false,
    reasoningEffort: null,
    canOverrideReasoningEffort: false,
    ocr: false,
    modelId: null,
    modelVersion: null,
    ...p,
  });
  const llm = (id: string, name: string, endpoint: string, model: string, kind: Provider['kind'] = 'cloud') =>
    service({
      id,
      name,
      kind,
      vision: true,
      endpoint,
      defaultEndpoint: endpoint,
      canOverrideEndpoint: true,
      model,
      defaultModel: model,
      canOverrideModel: true,
      canOverrideReasoningEffort: true,
    });
  const providers: Provider[] = [
    service({ id: 'deepl', name: 'DeepL' }),
    llm('openai', 'OpenAI', 'https://api.openai.com/v1/', 'gpt-4o-mini'),
    service({ id: 'google', name: 'Google Translate' }),
    service({ id: 'translation.local.hy-mt3-1.8b', name: 'Hy-MT3 1.8B Q8_0 (offline)', kind: 'local', selectable: false, credentials: [], modelId: 'hy-mt3-1.8b', modelVersion: '1.0.0' }),
    service({ id: 'translation.local.hy-mt3-7b', name: 'Hy-MT3 7B Q4_K_M · best quality, needs about 5.5 GB of graphics memory (offline)', kind: 'local', selectable: false, credentials: [], modelId: 'hy-mt3-7b', modelVersion: '1.0.0' }),
    service({ id: 'ocr.google-cloud-vision', name: 'Google Cloud Vision', translation: false, ocr: true }),
    service({
      id: 'ocr.baidu',
      name: 'Baidu OCR',
      translation: false,
      ocr: true,
      credentials: [
        { referenceId: 'ocr.baidu.client-id', name: 'Client ID', present: false },
        { referenceId: 'ocr.baidu.client-secret', name: 'Client secret', present: false },
      ],
    }),
  ];

  // Mirrors the signed catalog: Hy-MT3 translation; PP-OCRv6 small detection and recognition
  // (balanced), plus PaddleOCR-VL for the accurate tier, and the PP-OCRv5 Korean recognizer for both.
  const unified = ['de', 'en', 'es', 'fr', 'it', 'ja', 'pl', 'pt', 'tr', 'zh-Hans', 'zh-Hant'];
  const ocrModel = (modelId: string, name: string, downloadBytes: number, sourceLanguages: string[], tier: LocalModel['tier']): LocalModel => ({ modelId, version: '6.0.0', name, kind: 'ocr', state: 'notInstalled', downloadBytes, license: 'Apache-2.0', runtime: 'ppocr-onnx-v6', sourceLanguages, targetLanguages: [], canInstall: true, canRemove: false, tier, prefersGpu: false });
  const models: LocalModel[] = [
    { modelId: 'hy-mt3-1.8b', version: '1.0.0', name: 'Hy-MT3 1.8B Q8_0', kind: 'translation', state: 'notInstalled', downloadBytes: 1_908_528_448, license: 'Apache-2.0', runtime: 'llama-cpp-hy-mt-v1', sourceLanguages: ['auto', 'en', 'ja', 'ko', 'zh-Hans', 'zh-Hant'], targetLanguages: ['en', 'ja', 'ko', 'zh-Hans', 'zh-Hant'], canInstall: true, canRemove: false, tier: 'fast', prefersGpu: true },
    { modelId: 'hy-mt3-7b', version: '1.0.0', name: 'Hy-MT3 7B Q4_K_M · best quality, needs about 5.5 GB of graphics memory', kind: 'translation', state: 'notInstalled', downloadBytes: 5_145_531_232, license: 'Apache-2.0', runtime: 'llama-cpp-hy-mt-v1', sourceLanguages: ['auto', 'en', 'ja', 'ko', 'zh-Hans', 'zh-Hant'], targetLanguages: ['en', 'ja', 'ko', 'zh-Hans', 'zh-Hant'], canInstall: true, canRemove: false, tier: 'accurate', prefersGpu: true },
    ocrModel('ppocr-v6-small-det', 'PP-OCRv6 small text detection', 9_881_397, [], 'balanced'),
    ocrModel('ppocr-v6-small-rec', 'PP-OCRv6 small text recognition', 21_309_957, unified, 'balanced'),
    { ...ocrModel('paddleocr-vl-1.6', 'PaddleOCR-VL 1.6 text recognition (graphics card)', 1_817_539_616, [], 'accurate'), runtime: 'llama-cpp-paddleocr-vl-v1', prefersGpu: true },
    { ...ocrModel('ppocr-v5-rec-ko', 'PP-OCRv5 Korean text recognition', 13_514_826, ['ko'], null), version: '5.0.0' },
  ];
  // Windows recognizer packs on the pretend PC; other languages need the PP-OCR packages.
  const windowsOcr = ['en-US', 'zh-Hans-CN'];
  const ocrPlan = (language: string, requested?: OcrTier): OcrPlan => {
    const [primary, script] = language.toLowerCase().split('-');
    const windows = windowsOcr.find((tag) => {
      const [p, s] = tag.toLowerCase().split('-');
      return p === primary && (!script || s === script);
    });
    const covered = primary === 'ko' || unified.some((l) => l.toLowerCase() === language.toLowerCase());
    const saved: Record<Settings['ocrBackend'], OcrTier> = { automatic: covered ? 'accurate' : windows ? 'fast' : 'balanced', windows: 'fast', local: 'balanced', localAccurate: 'accurate' };
    const tier = requested ?? saved[settings.ocrBackend];
    if (language === 'auto') return { engine: 'windows', recognizerTag: null, models: [], tier };
    if (tier === 'fast') return { engine: windows ? 'windows' : 'none', recognizerTag: windows ?? null, models: [], tier };
    const recognizer = primary === 'ko' ? 'ppocr-v5-rec-ko' : covered ? 'ppocr-v6-small-rec' : null;
    if (!recognizer) return { engine: 'none', recognizerTag: null, models: [], tier };
    const ids = ['ppocr-v6-small-det', recognizer, ...(tier === 'accurate' ? ['paddleocr-vl-1.6'] : [])];
    const needed = ids.map((id) => models.find((m) => m.modelId === id)!);
    return { engine: 'ppocr', recognizerTag: null, models: needed, tier };
  };
  let modelCancel: (() => void) | null = null;

  const defaultGroup = uuid();
  const profiles: (ProfileSettings & { providerId: string; targetLiveId: string | null; ocrProviderId?: string | null })[] = [];
  if (query.has('profiles')) {
    profiles.push(makeProfile('Persona 5 Royal', targets[1].id, [{ x: 0.1, y: 0.7, width: 0.8, height: 0.22 }], 'deepl', 'ja', 'en', 'continuous'));
    profiles.push(makeProfile('Ys VIII', null, [{ x: 0, y: 0, width: 1, height: 1 }], 'deepl', 'ja', 'en', 'onHotkey'));
  }

  const glossaries = new Map<string, GlossaryView>();
  let runtime: RuntimeState = { phase: 'stopped', paused: false, overlayVisible: true, profileId: null, profileName: null, errorCode: null, targetClosed: false, localModelsOnCpu: false, localModelsError: null };
  let update: UpdateState = { status: 'idle', currentVersion: '0.2.0', availableVersion: null, signed: false, errorCode: null };

  function makeProfile(
    name: string,
    liveId: string | null,
    rects: { x: number; y: number; width: number; height: number }[],
    providerId: string,
    source: string,
    target: string,
    triggerMode: 'continuous' | 'onHotkey',
  ) {
    const channel = (): Channel => ({
      channelId: uuid(),
      translationGroupId: defaultGroup,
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
    });
    return {
      profileId: uuid(),
      name,
      sourceLanguage: source,
      targetLanguage: target,
      gameName: name,
      gameDescription: '',
      historyEnabled: true,
      historyPanelEntryCount: 8,
      speechEnabled: false,
      speechVoiceId: '',
      providerId,
      targetLiveId: liveId,
      translationGroups: [{ id: defaultGroup, name: 'Default' }],
      activeTranslationGroupId: defaultGroup,
      targets: [
        {
          targetId: uuid(),
          name,
          regions: rects.map((r, i) => ({
            regionId: uuid(),
            name: rects.length === 1 && r.width === 1 ? 'Whole window' : `Area ${i + 1}`,
            enabled: true,
            ...r,
            priority: 0 as const,
            intervalMs: 250,
            triggerMode,
            translationEnabled: true,
            providerId,
            overlayMode: 'Replace',
            backgroundMode: 'Restore',
            blurRadius: 8,
            backgroundColor: null,
            opacity: 0.85,
            outlineColor: null,
            outlineWidth: 1,
            preferredFontSize: 24,
            lockDegradation: false,
            visionFallbackEnabled: false,
            visionFallbackProviderId: '',
            visionFallbackMinimumConfidence: 0.6,
            channels: [channel()],
          })),
        },
      ],
    };
  }

  const summary = (p: (typeof profiles)[number]): ProfileSummary => ({
    id: p.profileId,
    name: p.name,
    targetName: p.targets[0]?.name ?? p.name,
    targetAvailable: p.targetLiveId !== null,
    liveTargetId: p.targetLiveId,
    sourceLanguage: p.sourceLanguage,
    targetLanguage: p.targetLanguage,
    providerId: p.providerId,
    regionCount: p.targets.reduce((n, t) => n + t.regions.length, 0),
  });

  const findProfile = (id: string) => {
    const p = profiles.find((x) => x.profileId === id);
    if (!p) throw new MockError('profile.notFound');
    return p;
  };
  const findProvider = (id: string) => {
    const p = providers.find((x) => x.id === id);
    if (!p) throw new MockError('provider.notFound');
    return p;
  };
  const refreshReady = (p: Provider) => {
    p.ready = p.selectable && p.credentials.every((c) => c.present);
  };
  const glossary = (id: string) => {
    let g = glossaries.get(id);
    if (!g) {
      g = {
        entries: [{ source: 'Morgana', target: 'Morgana', notes: 'Cat. Keep the name.' }],
        suggestions: [],
        stylePrompts: [
          { version: 1, name: 'Casual', template: 'Keep the tone casual and keep honorifics.', createdAt: new Date(Date.now() - 86400000).toISOString() },
        ],
        activeStylePrompt: 1,
      };
      glossaries.set(id, g);
    }
    return g;
  };
  const setRuntime = (next: Partial<RuntimeState>) => {
    runtime = { ...runtime, ...next };
    emit('runtime.state', runtime);
    return runtime;
  };
  const setUpdate = (next: Partial<UpdateState>) => {
    update = { ...update, ...next };
    emit('update.state', update);
    return update;
  };

  const sourceLanguages = (zh: boolean) => [
    { code: 'auto', name: zh ? '自动检测' : 'Detect automatically' },
    ...targetLanguages(zh),
  ];
  const targetLanguages = (zh: boolean) =>
    [
      ['zh-Hans', 'Chinese (Simplified)', '简体中文'],
      ['zh-Hant', 'Chinese (Traditional)', '繁体中文'],
      ['en', 'English', '英语'],
      ['ja', 'Japanese', '日语'],
      ['ko', 'Korean', '韩语'],
      ['fr', 'French', '法语'],
      ['de', 'German', '德语'],
      ['es', 'Spanish', '西班牙语'],
      ['ru', 'Russian', '俄语'],
    ].map(([code, en, cn]) => ({ code, name: zh ? cn : en }));

  const handlers: { [M in MethodName]: Handler<M> } = {
    'app.hello': () => ({ protocolVersion: PROTOCOL_VERSION, appVersion: update.currentVersion, settings }),
    'app.closeChoice': () => null,
    'settings.get': () => settings,
    'settings.update': (patch) => Object.assign(settings, patch),
    'languages.list': () => {
      const zh = settings.uiLanguage === 'zh-CN';
      return { source: sourceLanguages(zh), target: targetLanguages(zh) };
    },
    'targets.list': async () => {
      await delay(150);
      return targets;
    },
    'targets.thumbnail': async ({ targetId }) => {
      const t = targets.find((x) => x.id === targetId);
      if (!t) throw new MockError('capture.target.notFound');
      if (!t.capturable) throw new MockError('capture.stillFrame.unavailable');
      await delay(120);
      const height = Math.round((320 * t.height) / t.width);
      return { imageUrl: drawFakeScene(t.name, 320, height), width: 320, height };
    },
    'ocr.test': async ({ targetId, sourceLanguage }) => {
      if (!targets.some((x) => x.id === targetId && x.capturable)) throw new MockError('capture.target.notFound');
      await delay(300);
      return { text: 'ようこそ、怪盗団へ。', latencyMs: 84, engineLanguage: sourceLanguage === 'auto' ? 'en-US' : sourceLanguage };
    },
    'ocr.plan': ({ sourceLanguage, tier }) => ocrPlan(sourceLanguage, tier),
    'hotkeys.targets': () =>
      profiles.flatMap((p) =>
        p.targets.map((t) => ({ profileId: p.profileId, profileTargetId: t.targetId, profileName: p.name, targetName: t.name })),
      ),
    'targets.snapshot': async ({ targetId }) => {
      const t = targets.find((x) => x.id === targetId);
      if (!t) throw new MockError('capture.target.notFound');
      if (!t.capturable) throw new MockError('capture.stillFrame.unavailable');
      await delay(200);
      const width = 1280;
      const height = Math.round((1280 * t.height) / t.width);
      return { imageUrl: drawFakeScene(t.name, width, height), width, height };
    },
    'providers.list': () => providers,
    'providers.setKey': ({ providerId, referenceId, secret }) => {
      const p = findProvider(providerId);
      if (!secret.trim()) throw new MockError('provider.secret.empty');
      p.credentials.forEach((c) => {
        if (!referenceId || c.referenceId === referenceId) c.present = true;
      });
      refreshReady(p);
      return p;
    },
    'providers.clearKey': ({ providerId, referenceId }) => {
      const p = findProvider(providerId);
      p.credentials.forEach((c) => {
        if (!referenceId || c.referenceId === referenceId) c.present = false;
      });
      refreshReady(p);
      return p;
    },
    'providers.test': async ({ providerId, targetLanguage }) => {
      const p = findProvider(providerId);
      await delay(400);
      if (!p.ready) return { ok: false, text: null, latencyMs: null, errorCode: 'provider.credential.missing' };
      const text = targetLanguage.startsWith('zh') ? '你好，冒险者。' : 'Hello, adventurer.';
      return { ok: true, text, latencyMs: 312, errorCode: null };
    },
    'providers.configure': ({ providerId, endpoint, model, reasoningEffort, apiKey }) => {
      const p = findProvider(providerId);
      // Only OpenAI-compatible services offer a reasoning effort, and only they may use a local HTTP server.
      if (endpoint !== null && !endpointAllowed(endpoint, p.canOverrideReasoningEffort)) throw new MockError('provider.endpoint.invalid');
      const nextEndpoint = endpoint ?? p.defaultEndpoint;
      const host = (url: string | null) => (url ? new URL(url).host : null);
      if (host(nextEndpoint) !== host(p.endpoint) && p.credentials.some((c) => c.present) && !apiKey)
        throw new MockError('provider.credential.reentryRequired');
      Object.assign(p, { endpoint: nextEndpoint, model: model ?? p.defaultModel, reasoningEffort });
      if (apiKey) p.credentials.forEach((c) => (c.present = true));
      refreshReady(p);
      return p;
    },
    'providers.addCustom': ({ name, endpoint, model, reasoningEffort, apiKey }) => {
      if (!name.trim()) throw new MockError('provider.name.invalid');
      if (!endpointAllowed(endpoint, true)) throw new MockError('provider.endpoint.invalid');
      if (!model.trim()) throw new MockError('provider.model.invalid');
      if (!apiKey.trim()) throw new MockError('provider.credential.empty');
      const p = llm(`llm.custom.${uuid().replace(/-/g, '')}`, name.trim(), endpoint, model.trim(), 'custom');
      p.reasoningEffort = reasoningEffort;
      p.credentials.forEach((c) => (c.present = true));
      refreshReady(p);
      providers.push(p);
      return p;
    },
    'providers.remove': ({ providerId }) => {
      const i = providers.findIndex((p) => p.id === providerId && p.kind === 'custom');
      if (i < 0) throw new MockError('provider.notFound');
      providers.splice(i, 1);
      return null;
    },
    'providers.importAdapter': async () => {
      await delay(200);
      const p = service({ id: `rest.${uuid().slice(0, 8)}`, name: 'My REST translator', kind: 'custom' });
      providers.push(p);
      return { provider: p };
    },
    'models.list': () => ({ catalogState: 'available', problem: null, strictOffline: settings.strictOffline, models }),
    'models.install': async ({ modelId, version }) => {
      const m = models.find((x) => x.modelId === modelId && x.version === version);
      if (!m) throw new MockError('model.notFound');
      if (modelCancel) throw new MockError('model.operation.busy');
      let cancelled = false;
      modelCancel = () => (cancelled = true);
      try {
        const files = ['model.onnx', 'tokenizer.json', 'manifest.json'];
        for (let step = 1; step <= 20; step++) {
          await delay(120);
          if (cancelled) throw new MockError('model.operation.cancelled');
          emit('models.progress', {
            modelId,
            version,
            file: files[Math.min(2, Math.floor(step / 7))],
            completedFiles: Math.floor((step * 3) / 20),
            totalFiles: 3,
            bytesReceived: Math.round((m.downloadBytes * step) / 20),
            totalBytes: m.downloadBytes,
          });
        }
        Object.assign(m, { state: 'installed', canInstall: false, canRemove: true });
        for (const p of providers.filter((x) => x.modelId === modelId)) {
          p.selectable = true;
          refreshReady(p);
        }
      } finally {
        modelCancel = null;
      }
      return { catalogState: 'available', problem: null, strictOffline: settings.strictOffline, models };
    },
    'models.remove': ({ modelId, version }) => {
      const m = models.find((x) => x.modelId === modelId && x.version === version);
      if (!m) throw new MockError('model.notFound');
      Object.assign(m, { state: 'notInstalled', canInstall: !settings.strictOffline, canRemove: false });
      for (const p of providers.filter((x) => x.modelId === modelId)) Object.assign(p, { selectable: false, ready: false });
      return { catalogState: 'available', problem: null, strictOffline: settings.strictOffline, models };
    },
    'models.cancel': () => {
      modelCancel?.();
      return null;
    },
    'profiles.list': () => profiles.map(summary),
    'profiles.export': async ({ profileId }) => {
      findProfile(profileId);
      await delay(150);
      return { saved: true };
    },
    'profiles.import': async () => {
      await delay(150);
      const imported = makeProfile('Imported game', null, [{ x: 0.1, y: 0.75, width: 0.8, height: 0.2 }], 'deepl', 'ja', 'en', 'continuous');
      profiles.push(imported);
      return { profileId: imported.profileId };
    },
    'profiles.saveQuick': (q) => {
      const target = targets.find((t) => t.id === q.targetId);
      if (!target) throw new MockError('capture.target.notFound');
      findProvider(q.providerId);
      const existing = q.profileId ? findProfile(q.profileId) : profiles.find((p) => p.name === q.name);
      if (q.ocrProviderId) findProvider(q.ocrProviderId);
      const fresh = { ...makeProfile(q.name, target.id, q.regions, q.providerId, q.sourceLanguage, q.targetLanguage, q.triggerMode), ocrProviderId: q.ocrProviderId };
      if (existing) {
        Object.assign(existing, { ...fresh, profileId: existing.profileId });
        return { profileId: existing.profileId };
      }
      profiles.push(fresh);
      return { profileId: fresh.profileId };
    },
    'profiles.delete': ({ profileId }) => {
      const i = profiles.findIndex((p) => p.profileId === profileId);
      if (i >= 0) profiles.splice(i, 1);
      return null;
    },
    'profiles.get': ({ profileId }) => {
      const { providerId: _p, targetLiveId: _t, ...rest } = findProfile(profileId);
      return structuredClone(rest);
    },
    'profiles.update': (next) => {
      const p = findProfile(next.profileId);
      for (const r of next.targets.flatMap((t) => t.regions)) {
        if (r.visionFallbackEnabled && !r.visionFallbackProviderId)
          throw new MockError('profile.ocr.visionFallbackProviderRequired');
        if (r.visionFallbackEnabled && settings.strictOffline) throw new MockError('profile.offline.visionFallback');
      }
      Object.assign(p, structuredClone(next));
      return next;
    },
    'runtime.state': () => runtime,
    'runtime.start': async ({ profileId }) => {
      const p = findProfile(profileId);
      if (!findProvider(p.providerId).ready) throw new MockError('runtime.provider.notReady');
      if (p.ocrProviderId ? !findProvider(p.ocrProviderId).ready : ocrPlan(p.sourceLanguage).models.some((m) => m.state !== 'installed'))
        throw new MockError('runtime.ocr.notReady');
      setRuntime({ phase: 'starting', profileId, profileName: p.name, errorCode: null, paused: false });
      await delay(500);
      const startFail = query.get('startFail');
      if (startFail) {
        setRuntime({ phase: 'faulted', profileId: null, profileName: null, errorCode: startFail });
        throw new MockError(startFail);
      }
      return setRuntime({ phase: 'running' });
    },
    'runtime.stop': async () => {
      setRuntime({ phase: 'stopping' });
      await delay(250);
      return setRuntime({ phase: 'stopped', profileId: null, profileName: null, paused: false });
    },
    'runtime.setPaused': ({ paused }) => setRuntime({ paused }),
    'runtime.setOverlayVisible': ({ visible }) => setRuntime({ overlayVisible: visible }),
    'runtime.translateNow': () => null,
    'runtime.dismiss': () => null,
    'runtime.toggleHistoryPanel': () => ({ visible: true }),
    'runtime.replaySpeech': () => ({ spoken: false }),
    'history.list': ({ profileId }) => {
      findProfile(profileId);
      return [
        { id: uuid(), time: new Date().toISOString(), sourceText: 'ようこそ、怪盗団へ。', region: 'Dialogue', translations: [{ label: 'Main', provider: 'DeepL', text: 'Welcome to the Phantom Thieves.' }] },
        { id: uuid(), time: new Date(Date.now() - 60000).toISOString(), sourceText: 'モルガナ：今夜はもう寝ようぜ。', region: 'Dialogue', translations: [{ label: 'Main', provider: 'DeepL', text: "Morgana: Let's call it a night." }] },
      ];
    },
    'glossary.get': ({ profileId }) => glossary(profileId),
    'glossary.upsert': ({ profileId, entry, replacing }) => {
      const g = glossary(profileId);
      g.entries = g.entries.filter((e) => e.source !== (replacing ?? entry.source)).concat(entry);
      return g;
    },
    'glossary.remove': ({ profileId, source }) => {
      const g = glossary(profileId);
      g.entries = g.entries.filter((e) => e.source !== source);
      return g;
    },
    'glossary.suggest': ({ profileId }) => {
      const g = glossary(profileId);
      if (runtime.phase !== 'running') throw new MockError('engine.runtime.notRunning');
      g.suggestions = [
        { source: '明智吾郎', kind: 'Person', occurrences: 6 },
        { source: 'ルブラン', kind: 'Place', occurrences: 4 },
      ].filter((s) => !g.entries.some((e) => e.source === s.source));
      return g;
    },
    'glossary.accept': ({ profileId, source, target }) => {
      const g = glossary(profileId);
      g.suggestions = g.suggestions.filter((s) => s.source !== source);
      g.entries = g.entries.concat({ source, target, notes: '' });
      return g;
    },
    'glossary.reject': ({ profileId, source }) => {
      const g = glossary(profileId);
      g.suggestions = g.suggestions.filter((s) => s.source !== source);
      return g;
    },
    'glossary.import': async ({ profileId }) => {
      const g = glossary(profileId);
      await delay(150);
      const imported = [
        { source: '怪盗団', target: 'Phantom Thieves', notes: '' },
        { source: 'ペルソナ', target: 'Persona', notes: '' },
      ];
      g.entries = g.entries.filter((e) => !imported.some((i) => i.source === e.source)).concat(imported);
      return g;
    },
    'glossary.export': () => ({ saved: true }),
    'glossary.savePrompt': ({ profileId, name, template }) => {
      const g = glossary(profileId);
      if (!name.trim() || !template.trim()) throw new MockError('stylePrompt.required');
      const version = Math.max(0, ...g.stylePrompts.map((p) => p.version)) + 1;
      g.stylePrompts = [{ version, name: name.trim(), template: template.trim(), createdAt: new Date().toISOString() }, ...g.stylePrompts];
      g.activeStylePrompt = version;
      return g;
    },
    'glossary.activatePrompt': ({ profileId, version }) => {
      const g = glossary(profileId);
      if (!g.stylePrompts.some((p) => p.version === version)) throw new MockError('stylePrompt.notFound');
      g.activeStylePrompt = version;
      return g;
    },
    'diagnostics.list': () => [
      { time: new Date().toISOString(), severity: 'info', code: 'app.startup', message: 'Infini-Transeon started.' },
      { time: new Date(Date.now() - 120000).toISOString(), severity: 'warning', code: 'update.checkFailed', message: 'Could not check for updates. Will try again next launch.' },
    ],
    'speech.voices': () => [
      { id: 'voice.en.aria', name: 'Microsoft Aria', language: 'en-US' },
      { id: 'voice.zh.xiaoxiao', name: 'Microsoft Xiaoxiao', language: 'zh-CN' },
    ],
    'update.state': () => update,
    'update.check': async () => {
      setUpdate({ status: 'checking' });
      await delay(500);
      return setUpdate({ status: 'upToDate' });
    },
    'update.respond': async ({ accept }) => {
      if (!accept) return null;
      setUpdate({ status: 'downloading' });
      await delay(1500);
      setUpdate({ status: 'readyToInstall' });
      return null;
    },
    'update.install': () => null,
  };

  if (query.has('update')) {
    setTimeout(() => {
      update = { ...update, status: 'available', availableVersion: '0.3.0', signed: query.get('update') !== 'unsigned' };
      emit('update.prompt', update);
    }, 300);
  }

  return {
    onMessage: (l) => {
      listener = l;
    },
    send: (request) => {
      const handler = handlers[request.method] as Handler<MethodName> | undefined;
      void (async () => {
        await delay(30);
        try {
          if (!handler) throw new MockError('bridge.method.unknown');
          const result = await handler(request.params as never);
          listener({ v: PROTOCOL_VERSION, kind: 'response', id: request.id, ok: true, result: structuredClone(result) });
        } catch (error) {
          const code = error instanceof MockError ? error.code : 'mock.failure';
          listener({ v: PROTOCOL_VERSION, kind: 'response', id: request.id, ok: false, error: { code, message: String(error) } });
        }
      })();
    },
  };
}
