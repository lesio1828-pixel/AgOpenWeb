// Magnum Monitor — local USB adapter control and read-only live telemetry.
(() => {
  const panel = document.getElementById('magnum-panel');
  const open = document.getElementById('ln-modules');
  const close = document.getElementById('mag-close');
  const magPopoutButton = document.getElementById('mag-popout');
  const modules = document.getElementById('modules-panel');
  const modulesClose = document.getElementById('modules-close');
  const message = document.getElementById('module-message');
  const agroPanel = document.getElementById('agrochem-panel');
  const magPortSelect = document.getElementById('mag-port');
  const magConnectButton = document.getElementById('mag-connect');
  const magRefreshPortsButton = document.getElementById('mag-refresh-ports');
  let magSelectedPort = null;
  let magLatestTelemetry = null;
  let magTelemetryAgeAtFetchMs = Infinity;
  let magTelemetryFetchedAt = 0;
  let magCurrentAlarm = null;
  let magAlarmAcknowledged = false;
  const magAlarmControls = {
    engine: { enabled: 'mag-alarm-engine-enabled', limit: 'mag-alarm-engine-limit', key: 'engine' },
    voltage: { enabled: 'mag-alarm-voltage-enabled', limit: 'mag-alarm-voltage-limit', key: 'voltage' },
    fuel: { enabled: 'mag-alarm-fuel-enabled', limit: 'mag-alarm-fuel-limit', key: 'fuel' }
  };
  if (!panel || !open || !close) return;
  const magnumOnly = new URLSearchParams(window.location.search).get('magnumMonitorOnly') === '1';
  if (magnumOnly) {
    window.magnumOnlyMode = true;
    panel.hidden = false;
    document.body.classList.add('magnum-popout');
    document.body.appendChild(panel);
    for (const child of document.body.children) {
      if (child !== panel) child.hidden = true;
    }
    if (magPopoutButton) magPopoutButton.hidden = true;
  }
  magPopoutButton?.addEventListener('click', () => {
    const url = new URL(window.location.href);
    url.searchParams.set('magnumMonitorOnly', '1');
    const popup = window.open(url.toString(), 'AgOpenWebMagnumMonitor',
      'popup=yes,width=620,height=850,resizable=yes,scrollbars=yes');
    if (!popup) {
      const status = document.getElementById('mag-updated');
      if (status) status.textContent = 'Przeglądarka zablokowała wyskakujące okno. Zezwól na popupy dla AgOpenWeb.';
    }
  });
  const appliedDate = document.getElementById('ag-applied-date');
  if (appliedDate && !appliedDate.value) {
    const today = new Date();
    appliedDate.value = [today.getFullYear(), String(today.getMonth() + 1).padStart(2, '0'), String(today.getDate()).padStart(2, '0')].join('-');
  }

  // WorkedAreaSqM is the authoritative unique painted-area delta. Sparse pose samples are
  // retained only to flag possible parallel-pass overlap; neither source proves liquid flow.
  const sprayStart = document.getElementById('ag-spray-start');
  const sprayPause = document.getElementById('ag-spray-pause');
  const sprayResume = document.getElementById('ag-spray-resume');
  const sprayFinish = document.getElementById('ag-spray-finish');
  const sprayStatus = document.getElementById('ag-spray-status');
  const sprayCompactToggle = document.getElementById('ag-spray-compact-toggle');
  const sprayMeasurePanel = document.querySelector('#agrochem-panel .ag-spray-measure');
  const sprayForm = sprayMeasurePanel?.closest('.agro-form');
  sprayCompactToggle?.addEventListener('click', () => {
    const compact = sprayMeasurePanel?.classList.toggle('is-compact') || false;
    sprayForm?.classList.toggle('is-spray-compact', compact);
    sprayCompactToggle.textContent = compact ? 'Pełny widok' : 'Tryb pomiaru';
    sprayCompactToggle.setAttribute('aria-expanded', compact ? 'true' : 'false');
  });
  let latestAgroStatus = null;
  let latestAgroStatusAt = 0;
  let latestAgroTick = null;
  let latestAgroTickAt = 0;
  let latestAgroScene = null;
  let spraySession = null;
  let lastAutoSteerState = false;
  let pendingAutoSteerStart = false;

  // Keep a recoverable local copy of an unfinished GPS measurement. The saved
  // copy is always marked paused: a reload must never resume spray capture.
  const spraySessionStorageKey = 'agopenweb.agrochem.spray-session.v1';
  let sprayPersistenceTimer = 0;
  let sprayPersistenceWarning = '';

  function persistSpraySessionNow() {
    try {
      if (!spraySession) {
        localStorage.removeItem(spraySessionStorageKey);
        sprayPersistenceWarning = '';
        return true;
      }
      const recoverable = {
        ...spraySession,
        running: false,
        pauseReason: spraySession.running
          ? 'odzyskano po przerwaniu aplikacji — pomiar wstrzymany'
          : (spraySession.pauseReason || 'pomiar wstrzymany')
      };
      localStorage.setItem(spraySessionStorageKey, JSON.stringify(recoverable));
      sprayPersistenceWarning = '';
      return true;
    } catch (error) {
      sprayPersistenceWarning = 'Nie udało się zabezpieczyć kopii pomiaru GPS w pamięci urządzenia: ' + error.message;
      return false;
    }
  }

  function scheduleSpraySessionPersistence() {
    // Throttle rather than debounce: renderSpraySession runs on every GPS tick,
    // so resetting a 750 ms debounce could otherwise prevent persistence forever.
    if (sprayPersistenceTimer) return;
    sprayPersistenceTimer = window.setTimeout(() => {
      sprayPersistenceTimer = 0;
      persistSpraySessionNow();
    }, 500);
  }

  function restoreSpraySession() {
    try {
      const raw = localStorage.getItem(spraySessionStorageKey);
      if (!raw) return;
      const saved = JSON.parse(raw);
      const points = saved?.trackPoints;
      if (!saved || typeof saved !== 'object' || !saved.identity
        || !Array.isArray(points) || points.length > 10000
        || !Number.isFinite(saved.areaSqM) || saved.areaSqM < 0
        || !Number.isFinite(saved.lastAreaSqM)
        || points.some(point => !point || !Number.isFinite(point.easting) || !Number.isFinite(point.northing))) {
        localStorage.removeItem(spraySessionStorageKey);
        return;
      }
      spraySession = {
        ...saved,
        running: false,
        trackSegmentPending: true,
        pauseReason: 'odzyskano niezapisany pomiar po ponownym uruchomieniu — sprawdź dane i wznów ręcznie'
      };
    } catch {
      try { localStorage.removeItem(spraySessionStorageKey); } catch { /* storage may be unavailable */ }
    }
  }

  function sprayFeedReady() {
    const statusFresh = performance.now() - latestAgroStatusAt < 2000;
    const tickFresh = performance.now() - latestAgroTickAt < 1500;
    const fixOk = Number(latestAgroStatus?.fixQuality) > 0 && Number(latestAgroTick?.fix) > 0;
    return statusFresh && tickFresh && fixOk && latestAgroScene?.hasField === true
      && Number.isFinite(latestAgroStatus?.workedAreaSqM);
  }

  function sprayIdentity() {
    return {
      field: document.getElementById('ag-field')?.value.trim() || '',
      parcels: (document.getElementById('ag-parcels')?.value || '').split(',').map(x => x.trim()).filter(Boolean).join('|'),
      product: document.getElementById('ag-product')?.value.trim() || '',
      crop: document.getElementById('ag-crop')?.value || '',
      width: Number(document.getElementById('ag-width')?.value),
      scene: activeSceneIdentity()
    };
  }

  function sprayIdentityReady() {
    const identity = sprayIdentity();
    return !!identity.product && !!identity.field && !!identity.parcels;
  }

  function sprayWidthReady() {
    const width = Number(document.getElementById('ag-width')?.value);
    return Number.isFinite(width) && width > 0 && width <= 24;
  }

  function activeSceneIdentity() {
    const scene = latestAgroScene;
    return scene?.hasField ? [scene.fieldName || '', scene.originLat, scene.originLon].join('|') : '';
  }

  function sameSprayIdentity(a, b) {
    return !!a && !!b && a.field === b.field && a.parcels === b.parcels
      && a.product === b.product && a.crop === b.crop && a.width === b.width && a.scene === b.scene;
  }

  function pauseSpray(reason) {
    if (!spraySession?.running) return;
    spraySession.running = false;
    spraySession.pauseReason = reason;
    spraySession.trackSegmentPending = true;
    const area = latestAgroStatus?.workedAreaSqM;
    if (Number.isFinite(area)) spraySession.lastAreaSqM = area;
  }

  function renderSpraySession() {
    scheduleSpraySessionPersistence();
    const running = !!spraySession?.running;
    const paused = !!spraySession && !running && !spraySession.finalized;
    if (sprayStart) sprayStart.disabled = !!spraySession || !sprayFeedReady() || !sprayWidthReady();
    if (sprayPause) sprayPause.disabled = !running;
    if (sprayResume) sprayResume.disabled = !paused || !sprayFeedReady() || !sprayWidthReady()
      || !sameSprayIdentity(spraySession?.identity, sprayIdentity());
    if (sprayFinish) sprayFinish.disabled = !spraySession || !!spraySession.finalized;
    if (!sprayStatus) return;
    if (!spraySession) {
      if (pendingAutoSteerStart) {
        sprayStatus.textContent = !sprayFeedReady()
          ? 'Autoprowadzenie włączone — oczekiwanie na poprawny fix GPS i licznik pokrycia.'
          : !sprayIdentityReady()
            ? 'Autoprowadzenie włączone — wybierz preparat, pole i działki Geoportalu, aby rozpocząć rejestrację.'
            : !sprayWidthReady()
              ? 'Autoprowadzenie włączone — wpisz rzeczywistą szerokość oprysku większą od 0 i nie większą niż 24 m.'
              : 'Autoprowadzenie włączone — uruchamianie rejestracji oprysku.';
      } else {
        sprayStatus.textContent = sprayFeedReady()
          ? 'Pokrycie GPS: połączono. Rozpocznij rejestrację, gdy oprysk będzie włączony.'
          : 'Pokrycie GPS: oczekiwanie na aktualne dane GPS i licznik pokrycia.';
      }
      return;
    }
    const ha = spraySession.areaSqM / 10000;
    const speed = Number.isFinite(latestAgroTick?.pose?.speed) ? latestAgroTick.pose.speed * 3.6 : null;
    const mode = spraySession.finalized ? 'Zakończono' : running
      ? (spraySession.startedByAutoSteer ? 'OPRYSK AKTYWNY — uruchomiono autoprowadzeniem' : 'OPRYSK AKTYWNY — rejestracja ręczna')
      : 'WSTRZYMANO';
    const identityOk = sameSprayIdentity(spraySession.identity, sprayIdentity());
    const trackCount = spraySession.trackPoints?.length || 0;
    sprayStatus.textContent = mode + ' · unikalne pokrycie: ' + ha.toFixed(3) + ' ha'
      + (speed == null ? '' : ' · GPS ' + speed.toFixed(1) + ' km/h')
      + (spraySession.pauseReason ? ' · ' + spraySession.pauseReason : '')
      + (!identityOk ? ' · zmieniono pole/preparat/uprawę — przywróć dane z chwili rozpoczęcia' : '')
      + (spraySession.coverageReset ? ' · licznik pokrycia został wyzerowany; pomiar może być niepełny' : '')
      + ' · ślad GPS: ' + trackCount + ' pkt'
      + (spraySession.trackCaptureLimited ? ' · osiągnięto limit punktów śladu' : '')
      + (sprayPersistenceWarning ? ' · ' + sprayPersistenceWarning : '');
  }

  function sampleSprayTrack() {
    if (!spraySession?.running || spraySession.trackCaptureLimited) return;
    const pose = latestAgroTick?.pose;
    if (!pose || !Number.isFinite(pose.e) || !Number.isFinite(pose.n)) return;
    const points = spraySession.trackPoints;
    const previous = points[points.length - 1];
    const distance = previous ? Math.hypot(pose.e - previous.easting, pose.n - previous.northing) : Infinity;
    if (previous && distance < 2.0) return;
    if (points.length >= 10000) { spraySession.trackCaptureLimited = true; return; }
    points.push({
      easting: Number(pose.e), northing: Number(pose.n),
      startsNewSegment: !previous || spraySession.trackSegmentPending || distance > 30
    });
    spraySession.trackSegmentPending = false;
  }

  window.addEventListener('agopenweb:scene', event => {
    latestAgroScene = event.detail || null;
    if (spraySession && spraySession.identity.scene !== activeSceneIdentity()) {
      pauseSpray('zmieniono aktywne pole w AgOpenWeb');
      spraySession.fieldChanged = true;
    }
    renderSpraySession();
  });

  window.addEventListener('agopenweb:status', event => {
    latestAgroStatus = event.detail || null;
    latestAgroStatusAt = performance.now();
    const area = latestAgroStatus?.workedAreaSqM;
    if (spraySession && Number.isFinite(area)) {
      const jobName = latestAgroStatus?.jobName || '';
      if (spraySession.jobName && jobName && spraySession.jobName !== jobName) {
        pauseSpray('zmieniono aktywne zadanie/pole');
        spraySession.fieldChanged = true;
      }
      if (spraySession.running && Number.isFinite(spraySession.lastAreaSqM)) {
        const delta = area - spraySession.lastAreaSqM;
        if (delta >= 0) spraySession.areaSqM += delta;
        else {
          spraySession.coverageReset = true;
          pauseSpray('wykryto reset licznika pokrycia');
        }
      }
      spraySession.lastAreaSqM = area;
      if (Number(latestAgroStatus?.fixQuality) <= 0)
        pauseSpray('utrata poprawnego fixa GPS — rejestracja wstrzymana');
    }
    renderSpraySession();
  });

  function startSpraySession(startedByAutoSteer = false) {
    const area = latestAgroStatus?.workedAreaSqM;
    const identity = sprayIdentity();
    identity.scene = activeSceneIdentity();
    if (!sprayFeedReady()) {
      if (sprayStatus) sprayStatus.textContent = 'Nie można rozpocząć: brak aktualnego licznika pokrycia lub poprawnego fixa GPS.';
      return false;
    }
    if (!identity.product || !identity.field || !identity.parcels) {
      if (sprayStatus) sprayStatus.textContent = 'Włączono autoprowadzenie, ale rejestracja oprysku nie ruszyła: wybierz preparat, pole i działki Geoportalu.';
      return false;
    }
    if (!sprayWidthReady()) {
      if (sprayStatus) sprayStatus.textContent = 'Nie można rozpocząć: wpisz rzeczywistą szerokość oprysku większą od 0 i nie większą niż 24 m.';
      return false;
    }
    pendingAutoSteerStart = false;
    spraySession = {
      startedAt: new Date().toISOString(), endedAt: null, areaSqM: 0,
      lastAreaSqM: area, running: true, finalized: false, coverageReset: false,
      pauseReason: '', identity, jobName: latestAgroStatus?.jobName || '',
      startedByAutoSteer, trackPoints: [], trackSegmentPending: true, trackCaptureLimited: false
    };
    sampleSprayTrack();
    renderSpraySession();
    return true;
  }

  window.addEventListener('agopenweb:tick', event => {
    latestAgroTick = event.detail || null;
    latestAgroTickAt = performance.now();
    const autoSteerNow = latestAgroTick?.op?.autoSteer === true;
    if (autoSteerNow && !lastAutoSteerState) pendingAutoSteerStart = true;
    if (autoSteerNow && pendingAutoSteerStart && !spraySession
      && sprayFeedReady() && sprayIdentityReady() && sprayWidthReady())
      startSpraySession(true);
    if (!autoSteerNow) {
      pendingAutoSteerStart = false;
      if (lastAutoSteerState && spraySession?.running)
        pauseSpray('autoprowadzenie wyłączone — rejestracja wstrzymana; zakończ zapis zabiegu');
    }
    lastAutoSteerState = autoSteerNow;
    if (spraySession?.running && Number(latestAgroTick?.fix) <= 0)
      pauseSpray('brak fixa GPS — rejestracja wstrzymana');
    else if (spraySession?.running) sampleSprayTrack();
    renderSpraySession();
  });

  sprayStart?.addEventListener('click', () => startSpraySession(false));

  sprayPause?.addEventListener('click', () => {
    if (!spraySession?.running) return;
    pauseSpray('wstrzymano ręcznie');
    renderSpraySession();
  });

  sprayResume?.addEventListener('click', () => {
    if (!spraySession || spraySession.finalized) return;
    if (!sprayFeedReady()) { sprayStatus.textContent = 'Nie można wznowić: oczekiwanie na poprawny fix GPS i licznik pokrycia.'; return; }
    if (!sameSprayIdentity(spraySession.identity, sprayIdentity())) {
      sprayStatus.textContent = 'Nie można wznowić: przywróć nazwę pola, działki, preparat i uprawę z chwili rozpoczęcia.';
      return;
    }
    spraySession.lastAreaSqM = latestAgroStatus.workedAreaSqM;
    spraySession.trackSegmentPending = true;
    spraySession.running = true;
    spraySession.pauseReason = '';
    renderSpraySession();
  });

  sprayFinish?.addEventListener('click', () => {
    if (!spraySession || spraySession.finalized) return;
    if (!sameSprayIdentity(spraySession.identity, sprayIdentity())) {
      sprayStatus.textContent = 'Nie można zakończyć zapisem: przywróć dane pola, działki, preparatu i uprawy z chwili rozpoczęcia.';
      return;
    }
    spraySession.running = false;
    spraySession.finalized = true;
    spraySession.endedAt = new Date().toISOString();
    renderSpraySession();
    document.getElementById('ag-save-treatment')?.click();
  });

  // A silent/disconnected transport must never leave the spray capture running.
  window.setInterval(() => {
    if (spraySession?.running && !sprayFeedReady())
      pauseSpray('brak świeżych danych GPS — rejestracja automatycznie wstrzymana');
    renderSpraySession();
  }, 500);

  restoreSpraySession();
  renderSpraySession();

  // Match WinForms: an unfinished GPS spray measurement must remain visible until
  // the operator finishes and saves it. Hiding the panel would conceal an unsaved track.
  function canHideAgrochemDuringSpray() {
    // Finalizing stops GPS collection, but the session is still unsaved until the
    // treatment API confirms persistence and the save handler clears spraySession.
    if (!spraySession) return true;
    if (sprayStatus) {
      sprayStatus.textContent = spraySession.finalized
        ? 'Pomiar zakończono, ale zabieg nie został jeszcze zapisany. Ponów zapis przed zamknięciem AgroChem.'
        : 'Nie można zamknąć AgroChem podczas aktywnego lub wstrzymanego pomiaru GPS. Zakończ pomiar i zapisz zabieg.';
    }
    return false;
  }

  // Warn before a browser/WebView shutdown or reload can discard an unsaved GPS track.
  window.addEventListener('beforeunload', event => {
    if (!spraySession) return;
    if (sprayPersistenceTimer) window.clearTimeout(sprayPersistenceTimer);
    persistSpraySessionNow();
    event.preventDefault();
    event.returnValue = '';
  });

  open.addEventListener('pointerdown', e => { e.stopPropagation(); modules.hidden = !modules.hidden; panel.hidden = true; if (geoPanel) endMapTap(); geoPanel.hidden = true; });
  modulesClose?.addEventListener('pointerdown', e => { e.stopPropagation(); modules.hidden = true; });
  document.getElementById('module-magnum')?.addEventListener('pointerdown', e => {
    e.stopPropagation();
    if (!canHideAgrochemDuringSpray()) return;
    modules.hidden = true; agroPanel.hidden = true; if (geoPanel) geoPanel.hidden = true; panel.hidden = false; refreshMagnumPorts();
  });
  document.getElementById('module-agrochem')?.addEventListener('pointerdown', e => { e.stopPropagation(); modules.hidden = true; panel.hidden = true; if (geoPanel) geoPanel.hidden = true; agroPanel.hidden = false; });
  document.getElementById('agrochem-close')?.addEventListener('pointerdown', e => {
    e.stopPropagation();
    if (!canHideAgrochemDuringSpray()) return;
    agroPanel.hidden = true;
  });
  document.getElementById('ag-tankmix-validate')?.addEventListener('click', async () => {
    const status = document.getElementById('ag-tankmix-result');
    const products = document.getElementById('ag-tankmix-products').value
      .split(/\r?\n/).map(x => x.trim()).filter(Boolean)
      .map(productName => ({ productName }));
    const request = {
      products,
      combinationEvidenceSource: document.getElementById('ag-tankmix-source').value.trim() || null,
      evidenceReviewedByOperator: document.getElementById('ag-tankmix-reviewed').checked
    };
    status.textContent = 'Sprawdzam dane mieszaniny…';
    try {
      const response = await fetch('/api/agrochem/tank-mix/validate', {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(request)
      });
      const data = await response.json();
      if (!response.ok) throw new Error(data.error || 'Błąd kontroli mieszaniny');
      status.textContent = data.status + ': ' + data.message +
        (data.evidenceSource ? ' Źródło: ' + data.evidenceSource : '');
    } catch (error) {
      status.textContent = 'Nie udało się sprawdzić mieszaniny: ' + error.message;
    }
  });
  document.getElementById('ag-calculate')?.addEventListener('click', async () => {
    const result = document.getElementById('ag-result');
    const number = id => Number(document.getElementById(id).value);
    const bbchText = document.getElementById('ag-bbch').value.trim();
    const draft = { crop: document.getElementById('ag-crop').value, product: document.getElementById('ag-product').value.trim(), target: document.getElementById('ag-target').value.trim(), bbch: bbchText ? Number(bbchText) : null, areaHa: number('ag-area'), dosePerHa: number('ag-dose'), doseUnit: document.getElementById('ag-unit').value, waterPerHa: number('ag-water'), effectiveSprayWidthMetres: number('ag-width') };
    result.textContent = 'Obliczam…';
    try {
      const response = await fetch('/api/agrochem/calculate', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(draft) });
      const data = await response.json();
      if (!response.ok) throw new Error(data.error || 'Błąd obliczeń');
      const x = data.calculation;
      result.textContent = `Łączna ilość preparatu: ${x.totalProduct} ${x.doseUnit.replace('/ha','')}\nŁączna ilość wody: ${x.totalWaterLitres} l\nPowierzchnia: ${x.areaHa} ha\nKontrola etykiety: NIEPOTWIERDZONA`;
    } catch (error) { result.textContent = 'Nie udało się obliczyć: ' + error.message; }
  });
  document.getElementById('ag-save-treatment')?.addEventListener('click', async () => {
    const result = document.getElementById('ag-result');
    if (spraySession && !spraySession.finalized) { result.textContent = 'Zakończ lub wstrzymaj rejestrację oprysku przed zapisaniem zabiegu.'; return; }
    if (spraySession?.finalized && !sameSprayIdentity(spraySession.identity, sprayIdentity())) { result.textContent = 'Dane pola lub preparatu zmieniły się podczas sesji. Przywróć dane z chwili rozpoczęcia, aby zapisać właściwy zabieg.'; return; }
    const value = id => document.getElementById(id).value.trim();
    const numeric = id => Number(value(id));
    const area = numeric('ag-area'), dose = numeric('ag-dose'), water = numeric('ag-water');
    const fieldName = value('ag-field');
    const parcelIds = value('ag-parcels').split(',').map(x => x.trim()).filter(Boolean);
    const uniqueParcelIds = [...new Set(parcelIds.map(x => x.toLocaleLowerCase('pl')))];
    if (!fieldName) { result.textContent = 'Podaj nazwę pola przed zapisaniem zabiegu.'; return; }
    if (!(area > 0 && dose > 0 && water > 0)) { result.textContent = 'Sprawdź powierzchnię, dawkę i ilość wody.'; return; }
    if (parcelIds.length > 10 || uniqueParcelIds.length !== parcelIds.length) {
      result.textContent = 'Lista działek jest nieprawidłowa: usuń powtórzenia i podaj maksymalnie 10 identyfikatorów.';
      return;
    }
    if (parcelIds.some(id => id.length > 100)) {
      result.textContent = 'Co najmniej jeden identyfikator działki przekracza 100 znaków.';
      return;
    }
    const knownParcelIds = new Set(geoportalFound.map(x => String(x.parcelId).toLocaleLowerCase('pl')));
    const selectedParcelIds = new Set(geoSelectedIds().map(x => x.toLocaleLowerCase('pl')));
    const unknownParcelIds = parcelIds.filter(id => !knownParcelIds.has(id.toLocaleLowerCase('pl')));
    const unselectedParcelIds = parcelIds.filter(id => !selectedParcelIds.has(id.toLocaleLowerCase('pl')));
    if (unknownParcelIds.length || unselectedParcelIds.length) {
      result.textContent = 'Nie można zapisać zabiegu: identyfikatory muszą pochodzić z aktualnego zaznaczenia działek Geoportalu. Wróć do Geoportalu i przenieś właściwe działki ponownie.';
      return;
    }
    const now = new Date();
    const record = {
      appliedAt: (value('ag-applied-date') ? new Date(value('ag-applied-date') + 'T12:00:00').toISOString() : now.toISOString()),
      fieldName,
      geoportalParcelIds: parcelIds,
      crop: value('ag-crop'),
      product: value('ag-product'),
      target: value('ag-target'),
      bbch: value('ag-bbch') ? Number(value('ag-bbch')) : null,
      areaHa: area,
      dosePerHa: dose,
      doseUnit: value('ag-unit'),
      waterPerHa: water,
      totalProduct: area * dose,
      totalWaterLitres: area * water,
      effectiveSprayWidthMetres: numeric('ag-width'),
      areaMeasurementMethod: agAreaMeasurementMethod,
      applicationHistoryComplete: document.getElementById('ag-history-complete').checked,
      additionalPreviousApplications: value('ag-previous-dates').split(',').map(x => x.trim()).filter(Boolean),
      labelVerification: 'NOT_VERIFIED',
      ...(spraySession?.finalized ? {
        coverageAreaSqM: Number(spraySession.areaSqM.toFixed(2)),
        coverageAreaHa: Number((spraySession.areaSqM / 10000).toFixed(4)),
        coverageStartedAt: spraySession.startedAt,
        coverageEndedAt: spraySession.endedAt,
        coverageMeasurementMethod: 'AGOPENWEB_FIELD_COVERAGE_DELTA',
        coverageTrackPoints: spraySession.trackPoints,
        coverageTrackPointsTruncated: !!spraySession.trackCaptureLimited
      } : {})
    };
    result.textContent = 'Zapisuję zabieg…';
    try {
      const response = await fetch('/api/agrochem/treatments', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(record) });
      const data = await response.json();
      if (!response.ok) {
        const details = (data.issues || []).map(x => x.message).filter(Boolean).join(' | ');
        throw new Error(details || data.error || 'Zapis odrzucony przez kontrolę etykiety');
      }
      const verificationNote = data.issues?.length
        ? '\n' + data.issues.map(x => '• ' + x.message).join('\n')
        : '';
      const overlapNote = data.gpsOverlap
        ? (data.gpsOverlap.hasPotentialOverlap
          ? '\nUwaga GPS: możliwe nakładanie przejazdów (' + data.gpsOverlap.potentialOverlapPairs +
            ' par odcinków, maks. szacowana szerokość ' +
            Number(data.gpsOverlap.maximumPotentialOverlapWidthMetres).toFixed(1) +
            ' m). To diagnostyka śladu — nie zmienia powierzchni pokrycia.'
          : '\nAnaliza GPS: nie wykryto długich, równoległych odcinków sugerujących nakładanie. To nie jest potwierdzenie przepływu cieczy.')
        : '';
      const trackLimitNote = data.gpsTrackTruncated
        ? '\nUwaga: ślad GPS osiągnął limit 10 000 próbek; analiza nakładek obejmuje tylko zapisany fragment.'
        : '';
      result.textContent = 'Zabieg zapisany. Kontrola etykiety: ' + data.labelVerification + verificationNote + overlapNote + trackLimitNote;
      if (spraySession?.finalized) spraySession = null;
      persistSpraySessionNow();
      renderSpraySession();
  refreshAgroTreatments();
    } catch (error) { result.textContent = 'Nie udało się zapisać zabiegu: ' + error.message; }
  });
  const geoPanel = document.getElementById('geoportal-panel');
  const geoStatus = document.getElementById('geoportal-status');
  const geoResults = document.getElementById('geoportal-results');
  const geoTransfer = document.getElementById('geoportal-transfer');
  const geoAggregate = document.getElementById('geoportal-aggregate');
  const geoAggregateStatus = document.getElementById('geoportal-aggregate-status');
  const geoSaveBoundary = document.getElementById('geoportal-save-boundary');
  const geoComponentWrap = document.getElementById('geoportal-component-wrap');
  const geoComponentSelect = document.getElementById('geoportal-component-select');
  let geoportalFound = [];
  let agFieldAutoGenerated = false;
  const agFieldInput = document.getElementById('ag-field');
  agFieldInput?.addEventListener('input', () => { agFieldAutoGenerated = false; });
  function geoportalFieldName(ids) {
    const records = ids.map(id => geoportalFound.find(x => x.parcelId === id)).filter(Boolean);
    if (!records.length || records.length !== ids.length) return '';
    const commune = [...new Set(records.map(x => x.commune).filter(Boolean))];
    const region = [...new Set(records.map(x => x.region).filter(Boolean))];
    const base = [...(commune.length === 1 ? commune : []), ...(region.length === 1 ? region : [])].join(' — ');
    const parcelNumbers = records.map(x => x.parcelNumber).filter(Boolean);
    const suffix = parcelNumbers.length === records.length ? ' — działki ' + parcelNumbers.join(', ') : '';
    return (base || 'Pole z Geoportalu') + suffix;
  }
  let geoportalAggregateWkt = null;
  let geoportalComponents = [];

  // Split a MULTIPOLYGON into independent POLYGON WKT values without confusing
  // interior rings (holes) with separate field components.
  function splitGeoportalPolygonComponents(wkt) {
    if (typeof wkt !== 'string') return [];
    const value = wkt.trim();
    const open = value.indexOf('(');
    if (open < 0) return [];
    const kind = value.slice(0, open).trim().toUpperCase();
    if (kind === 'POLYGON') return [{ wkt: 'POLYGON ' + value.slice(open), rings: [...value.matchAll(/\(([^()]+)\)/g)].length }];
    if (kind !== 'MULTIPOLYGON') return [];

    const body = value.slice(open + 1, value.lastIndexOf(')'));
    const components = [];
    let depth = 1, start = -1;
    for (let i = 0; i < body.length; i++) {
      const ch = body[i];
      if (ch === '(') {
        if (depth === 1) start = i;
        depth++;
      } else if (ch === ')') {
        depth--;
        if (depth === 1 && start >= 0) {
          const polygon = body.slice(start, i + 1);
          components.push({ wkt: 'POLYGON ' + polygon, rings: [...polygon.matchAll(/\(([^()]+)\)/g)].length });
          start = -1;
        }
        if (depth < 1) return [];
      }
    }
    return depth === 1 && components.length ? components : [];
  }

  function clearGeoportalAggregate() {
    geoportalAggregateWkt = null;
    geoportalComponents = [];
    geoComponentSelect.replaceChildren();
    geoComponentWrap.hidden = true;
    geoSaveBoundary.disabled = true;
    window.setGeoportalAggregateGeometry?.(null);
  }

  function selectGeoportalComponent(index, announce = true) {
    const component = geoportalComponents[index];
    if (!component) {
      clearGeoportalAggregate();
      return;
    }
    geoportalAggregateWkt = component.wkt;
    window.setGeoportalAggregateGeometry?.(component.wkt);
    geoSaveBoundary.disabled = false;
    if (announce) geoAggregateStatus.textContent = 'Podgląd części ' + (index + 1) + ' z ' + geoportalComponents.length
      + ' (' + component.rings + ' pierścieni). Zapis obejmie tylko tę część i jej granice wewnętrzne.';
  }

  geoComponentSelect?.addEventListener('change', () => selectGeoportalComponent(Number(geoComponentSelect.value)));

  // Geodesic area on a spherical Earth; WKT coordinates are longitude/latitude in EPSG:4326.
  // For each polygon, subtract interior rings (holes) from the exterior ring.
  function geoportalRingAreaHa(coordinates) {
    const points = coordinates.split(',').map(pair => pair.trim().split(/\s+/).map(Number));
    if (points.length < 4 || points.some(p => p.length < 2 || !Number.isFinite(p[0]) || !Number.isFinite(p[1]))) return null;
    const radius = 6371008.8;
    let sum = 0;
    for (let i = 0; i < points.length - 1; i++) {
      const lon1 = points[i][0] * Math.PI / 180, lat1 = points[i][1] * Math.PI / 180;
      const lon2 = points[i + 1][0] * Math.PI / 180, lat2 = points[i + 1][1] * Math.PI / 180;
      let deltaLon = lon2 - lon1;
      if (deltaLon > Math.PI) deltaLon -= 2 * Math.PI;
      else if (deltaLon < -Math.PI) deltaLon += 2 * Math.PI;
      sum += deltaLon * (2 + Math.sin(lat1) + Math.sin(lat2));
    }
    const area = Math.abs(sum * radius * radius / 2) / 10000;
    return Number.isFinite(area) && area > 0 ? area : null;
  }

  function geoportalGeometryAreaHa(wkt) {
    const components = splitGeoportalPolygonComponents(wkt);
    if (!components.length) return null;
    let total = 0;
    for (const component of components) {
      const rings = [...component.wkt.matchAll(/\(([^()]+)\)/g)].map(match => geoportalRingAreaHa(match[1]));
      if (!rings.length || rings.some(area => area == null)) return null;
      total += Math.max(0, rings[0] - rings.slice(1).reduce((sum, area) => sum + area, 0));
    }
    return Number.isFinite(total) && total > 0 ? total : null;
  }

  const agAreaInput = document.getElementById('ag-area');
  let agAreaWasEdited = false;
  let agAreaMeasurementMethod = 'MANUAL_ENTRY';
  let lastGeoportalTransferIds = null;
  agAreaInput?.addEventListener('input', () => {
    agAreaWasEdited = true;
    agAreaMeasurementMethod = 'MANUAL_ENTRY';
  });

  function geoSelectedIds() {
    return [...geoResults.querySelectorAll('input[type="checkbox"]:checked')].map(x => x.value);
  }
  function sameGeoportalSelection(ids) {
    const selected = geoSelectedIds();
    if (ids.length !== selected.length) return false;
    const expected = [...ids].sort();
    const actual = [...selected].sort();
    return expected.every((id, index) => id === actual[index]);
  }
  function updateGeoActions() {
    const count = geoSelectedIds().length;
    geoTransfer.disabled = count === 0;
    geoAggregate.disabled = count < 2;
    window.setGeoportalMapGeometries?.(geoportalFound.filter(x => geoSelectedIds().includes(x.parcelId)));
  }
  document.getElementById('module-geoportal')?.addEventListener('pointerdown', e => {
    e.stopPropagation();
    if (!canHideAgrochemDuringSpray()) return;
    endMapTap(); modules.hidden = true; panel.hidden = true; agroPanel.hidden = true; geoPanel.hidden = false;
  });
  document.getElementById('geoportal-close')?.addEventListener('pointerdown', e => { e.stopPropagation(); endMapTap(); geoPanel.hidden = true; });
  geoResults?.addEventListener('change', () => { clearGeoportalAggregate(); updateGeoActions(); });
  document.getElementById('geoportal-search')?.addEventListener('click', async () => {
    const raw = document.getElementById('geoportal-query').value;
    const parcelIds = raw.split(/[\n,;]+/).map(x => x.trim()).filter(Boolean);
    if (!parcelIds.length) { geoStatus.textContent = 'Wpisz identyfikator działki lub obręb i numer.'; return; }
    if (parcelIds.length > 10) { geoStatus.textContent = 'Jednorazowo można wyszukać maksymalnie 10 pozycji.'; return; }
    geoStatus.textContent = 'Łączę się z ULDK GUGiK…';
    geoResults.replaceChildren(); geoportalFound = []; clearGeoportalAggregate(); updateGeoActions();
    try {
      const response = await fetch('/api/geoportal/lookup', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ parcelIds }) });
      const data = await response.json();
      if (!response.ok) throw new Error(data.error || 'Błąd wyszukiwania');
      geoportalFound = (data.results || []).filter(x => x.found && x.parcelId);
      for (const item of data.results || []) {
        const row = document.createElement('label');
        row.className = 'geo-result-row';
        if (item.found) {
          const check = document.createElement('input'); check.type = 'checkbox'; check.value = item.parcelId; check.checked = true;
          row.append(check);
          const text = document.createElement('span');
          text.append(document.createTextNode(item.parcelId + ' — ' + [item.commune, item.region, item.parcelNumber].filter(Boolean).join(', ')));
          const detail = document.createElement('small'); detail.textContent = [item.county, item.voivodeship].filter(Boolean).join(', ');
          text.append(detail); row.append(text);
        } else {
          const text = document.createElement('span'); text.textContent = item.query + ': ' + (item.message || 'Nie znaleziono.');
          row.append(text);
        }
        geoResults.append(row);
      }
      geoStatus.textContent = 'Znaleziono ' + geoportalFound.length + ' rekordów działek. Zaznacz te, które chcesz wykorzystać.';
      updateGeoActions();
    } catch (error) { geoStatus.textContent = 'Błąd ULDK: ' + error.message; }
  });
  async function searchGeoportalLocality() {
    const input = document.getElementById('geoportal-locality');
    const button = document.getElementById('geoportal-location-search');
    const locality = input?.value.trim() || '';
    if (locality.length < 2) { geoStatus.textContent = 'Wpisz nazwę miejscowości.'; return; }
    button.disabled = true;
    geoStatus.textContent = 'Szukam miejscowości w Polsce…';
    try {
      const response = await fetch('/api/geoportal/location', {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ locality })
      });
      const data = await response.json();
      if (!response.ok) throw new Error(data.error || 'Nie znaleziono miejscowości.');
      if (typeof window.geoportalCenterAt !== 'function'
          || !window.geoportalCenterAt(data.latitude, data.longitude))
        throw new Error('Nie można wyśrodkować mapy na zwróconych współrzędnych.');
      geoStatus.textContent = 'Mapa wyśrodkowana na: ' + data.displayName + '. ' +
        (data.attribution || 'OpenStreetMap / Nominatim') +
        '. Teraz wskaż działkę na mapie albo wyszukaj jej identyfikator w ULDK.';
    } catch (error) { geoStatus.textContent = 'Wyszukiwanie miejscowości nieudane: ' + error.message; }
    finally { button.disabled = false; }
  }
  document.getElementById('geoportal-location-search')?.addEventListener('click', searchGeoportalLocality);
  document.getElementById('geoportal-locality')?.addEventListener('keydown', event => {
    if (event.key === 'Enter') searchGeoportalLocality();
  });
  document.getElementById('geoportal-pick-map')?.addEventListener('click', e => {
    e.stopPropagation();
    geoStatus.textContent = 'Dotknij mapy wewnątrz działki, którą chcesz dodać.';
    startMapTap({
      hint: 'Wskaż działkę na mapie',
      onTap: async (east, north) => {
        endMapTap();
        try {
          const longitude = enToLon(east), latitude = enToLat(north);
          const response = await fetch('/api/geoportal/identify', {
            method: 'POST', headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ longitude, latitude })
          });
          const data = await response.json();
          if (!response.ok) throw new Error(data.error || 'Nie znaleziono działki');
          const items = (data.results || []).filter(x => x.found && x.parcelId);
          if (!items.length) throw new Error('ULDK nie zwrócił identyfikatora działki.');
          let added = 0;
          for (const item of items) {
            if (geoportalFound.some(x => x.parcelId === item.parcelId)) continue;
            geoportalFound.push(item);
            const row = document.createElement('label');
            row.className = 'geo-result-row';
            const check = document.createElement('input'); check.type = 'checkbox'; check.value = item.parcelId; check.checked = true;
            row.append(check);
            const text = document.createElement('span');
            text.append(document.createTextNode(item.parcelId + ' — ' + [item.commune, item.region, item.parcelNumber].filter(Boolean).join(', ')));
            const detail = document.createElement('small'); detail.textContent = [item.county, item.voivodeship].filter(Boolean).join(', ');
            text.append(detail); row.append(text); geoResults.append(row); added++;
          }
          geoStatus.textContent = added
            ? 'Dodano ' + added + ' działek wskazanych na mapie. Możesz wskazać kolejne.'
            : 'Ta działka jest już na liście.';
          updateGeoActions();
        } catch (error) {
          geoStatus.textContent = 'Błąd identyfikacji działki: ' + error.message;
        }
      }
    });
  });
  document.getElementById('geoportal-pick-gps')?.addEventListener('click', event => {
    event.stopPropagation();
    // A buffered pose can remain drawable briefly after the receiver stops sending
    // valid fixes. Require fresh Status + Tick frames and a positive fix before ULDK.
    const now = performance.now();
    const statusFresh = now - latestAgroStatusAt < 2000;
    const tickFresh = now - latestAgroTickAt < 1500;
    const fixOk = Number(latestAgroStatus?.fixQuality) > 0
      && Number(latestAgroTick?.fix) > 0
      && latestAgroStatus?.gpsOk !== false;
    if (!statusFresh || !tickFresh || !fixOk) {
      geoStatus.textContent = 'Brak aktualnego, poprawnego fixa GPS. Sprawdź odbiornik i poczekaj na świeże dane.';
      return;
    }
    const pose = typeof renderPose === 'function' ? renderPose() : null;
    if (!pose || !Number.isFinite(pose.e) || !Number.isFinite(pose.n)) {
      geoStatus.textContent = 'Brak aktualnej pozycji pojazdu GPS.';
      return;
    }
    // Reuse the same ULDK identify path as a finger tap, at the live vehicle position.
    document.getElementById('geoportal-pick-map')?.click();
    if (mapTap && typeof mapTap.onTap === 'function') mapTap.onTap(pose.e, pose.n);
    else geoStatus.textContent = 'Nie udało się uruchomić identyfikacji działki.';
  });
  let agroFetchedHistoryDates = [];
  let agroHistoryKey = '';
  async function refreshAgroHistory(showErrors = false) {
    const parcelIds = document.getElementById('ag-parcels').value.split(',').map(x => x.trim()).filter(Boolean);
    const product = document.getElementById('ag-product').value.trim();
    const crop = document.getElementById('ag-crop').value;
    const status = document.getElementById('ag-history-status');
    if (!parcelIds.length) {
      agroFetchedHistoryDates = []; agroHistoryKey = '';
      if (status) status.textContent = 'Historia działek: wybierz działki z Geoportalu, aby pobrać wcześniejsze zabiegi.';
      return [];
    }
    if (!product) {
      if (status) status.textContent = 'Historia działek: działki wybrane; wpisz preparat, aby wyszukać historię tego środka.';
      return [];
    }
    const key = [parcelIds.slice().sort().join('|'), product.toLocaleLowerCase('pl'), crop].join('::');
    if (key === agroHistoryKey) return agroFetchedHistoryDates;
    if (status) status.textContent = 'Pobieram historię zabiegów dla wybranych działek…';
    try {
      const response = await fetch('/api/agrochem/treatments/history', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ parcelIds, product, crop }), cache: 'no-store' });
      const data = await response.json();
      if (!response.ok) throw new Error(data.error || 'HTTP ' + response.status);
      agroFetchedHistoryDates = (data.dates || []).map(x => String(x).slice(0, 10));
      agroHistoryKey = key;
      if (status) status.textContent = 'Historia ewidencji: ' + agroFetchedHistoryDates.length + ' wcześniejszych zabiegów tym preparatem na wybranych działkach. To nie potwierdza kompletności historii.';
      return agroFetchedHistoryDates;
    } catch (error) {
      if (status) status.textContent = 'Nie udało się pobrać historii: ' + error.message;
      if (showErrors) throw error;
      return [];
    }
  }
  document.getElementById('ag-product')?.addEventListener('change', () => refreshAgroHistory());
  document.getElementById('ag-crop')?.addEventListener('change', () => refreshAgroHistory());
  geoTransfer?.addEventListener('click', async () => {
    const ids = geoSelectedIds();
    if (!ids.length) return;
    const transferKey = [...ids].sort().join('|');
    if (lastGeoportalTransferIds !== null && transferKey !== lastGeoportalTransferIds) {
      agAreaWasEdited = false;
      if (agAreaInput) agAreaInput.value = '';
      agAreaMeasurementMethod = 'MANUAL_ENTRY';
    }
    lastGeoportalTransferIds = transferKey;
    const result = document.getElementById('ag-result');
    let areaGeometry = null;
    if (ids.length === 1) {
      areaGeometry = geoportalFound.find(x => x.parcelId === ids[0])?.geometryWkt || null;
    } else {
      result.textContent = 'Pobieram połączoną geometrię i obliczam powierzchnię…';
      try {
        const response = await fetch('/api/geoportal/aggregate', {
          method: 'POST', headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ parcelIds: ids }), cache: 'no-store'
        });
        const data = await response.json();
        if (!response.ok) throw new Error(data.error || 'Błąd ULDK');
        if (!sameGeoportalSelection(ids)) throw new Error('Zaznaczenie działek zmieniło się. Powtórz przeniesienie.');
        areaGeometry = data.geometryWkt || null;
      } catch (error) {
        if (!sameGeoportalSelection(ids)) {
          geoStatus.textContent = 'Zaznaczenie działek zmieniło się podczas pobierania geometrii. Nie przeniesiono nieaktualnego zestawu; wybierz działki ponownie.';
          return;
        }
        result.textContent = 'Działki przeniesiono, ale powierzchni nie udało się pobrać: ' + error.message + '. Wpisz ją ręcznie.';
      }
    }

    // Commit the transfer to AgroChem only after the asynchronous geometry request
    // has completed and the operator's selection is still exactly the same.
    if (!sameGeoportalSelection(ids)) {
      geoStatus.textContent = 'Zaznaczenie działek zmieniło się. Nie przeniesiono nieaktualnego zestawu; wybierz działki ponownie.';
      return;
    }
    const first = geoportalFound.find(x => ids.includes(x.parcelId));
    document.getElementById('ag-parcels').value = ids.join(', ');
    if (first && (!document.getElementById('ag-field').value.trim() || agFieldAutoGenerated)) {
      const generatedName = geoportalFieldName(ids);
      if (generatedName) {
        document.getElementById('ag-field').value = generatedName;
        agFieldAutoGenerated = true;
      }
    }

    const measuredArea = areaGeometry ? geoportalGeometryAreaHa(areaGeometry) : null;
    if (measuredArea != null && !agAreaWasEdited) {
      agAreaInput.value = measuredArea.toFixed(2);
      agAreaMeasurementMethod = 'GEOportal';
      result.textContent = 'Przeniesiono ' + ids.length + ' działek. Powierzchnia z geometrii ULDK: ' + measuredArea.toFixed(2) + ' ha. Możesz ją ręcznie skorygować.';
    } else if (agAreaWasEdited) {
      result.textContent = 'Przeniesiono ' + ids.length + ' działek. Zachowano ręcznie wpisaną powierzchnię (' + agAreaInput.value + ' ha); nie nadpisano jej danymi Geoportalu.';
    } else {
      result.textContent = 'Przeniesiono ' + ids.length + ' działek, ale nie udało się wiarygodnie obliczyć powierzchni z geometrii. Wpisz powierzchnię ręcznie.';
    }
    geoPanel.hidden = true; agroPanel.hidden = false;
    refreshAgroHistory();
  });
  geoAggregate?.addEventListener('click', async () => {
    const parcelIds = geoSelectedIds();
    if (parcelIds.length < 2) return;
    clearGeoportalAggregate();
    geoAggregateStatus.textContent = 'Pobieram geometrię każdej działki z ULDK i łączę lokalnie…';
    try {
      const response = await fetch('/api/geoportal/aggregate', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ parcelIds }) });
      const data = await response.json();
      if (!response.ok) throw new Error(data.error || 'Nie udało się połączyć geometrii');
      if (!sameGeoportalSelection(parcelIds)) throw new Error('Zaznaczenie działek zmieniło się podczas łączenia. Powtórz operację.');
      const components = splitGeoportalPolygonComponents(data.geometryWkt);
      if (!components.length) throw new Error('Wynik zawiera geometrię, której nie można bezpiecznie podzielić na części POLYGON.');
      geoportalComponents = components;
      geoComponentSelect.replaceChildren();
      if (components.length > 1) {
        components.forEach((component, index) => {
          const option = document.createElement('option');
          option.value = String(index);
          option.textContent = 'Część ' + (index + 1) + ' — ' + component.rings + ' pierścieni';
          geoComponentSelect.append(option);
        });
        geoComponentWrap.hidden = false;
        geoComponentSelect.value = '0';
        selectGeoportalComponent(0, false);
        geoAggregateStatus.textContent = 'Wynik zawiera MULTIPOLYGON z ' + components.length + ' oddzielnymi częściami. Wybierz część do podglądu i zapisu. Każdą część zapisuj jako osobne pole.';
      } else {
        geoComponentWrap.hidden = true;
        selectGeoportalComponent(0, false);
        geoAggregateStatus.textContent = 'Połączona geometria POLYGON dla ' + data.parcelIds.length + ' działek jest widoczna na mapie (EPSG:4326). Możesz zatwierdzić zapis jako granicę otwartego pola.';
      }
    } catch (error) { geoAggregateStatus.textContent = 'Błąd łączenia: ' + error.message; }
  });
  geoSaveBoundary?.addEventListener('click', e => {
    e.stopPropagation();
    const wkt = (geoportalAggregateWkt || '').trim();
    if (!/^POLYGON\s*\(/i.test(wkt) || !wkt.endsWith(')')) {
      geoAggregateStatus.textContent = 'Brak poprawnej geometrii POLYGON. Wygeneruj połączony obrys ponownie.';
      return;
    }
    if (!iHoldControl) {
      geoAggregateStatus.textContent = 'Przejmij sterowanie AgOpenWeb, aby zapisać granicę pola.';
      return;
    }
    if (!scene?.hasField) {
      geoAggregateStatus.textContent = 'Najpierw otwórz pole w AgOpenWeb.';
      return;
    }
    // Preserve interior rings as inner boundaries. Reject open, malformed or degenerate rings.
    const matches = [...wkt.matchAll(/\(([^()]+)\)/g)];
    const rings = matches.map(match => {
      const points = [];
      for (const pair of match[1].split(',')) {
        const xy = pair.trim().split(/\s+/).map(Number);
        if (xy.length !== 2 || !Number.isFinite(xy[0]) || !Number.isFinite(xy[1])
            || Math.abs(xy[0]) > 180 || Math.abs(xy[1]) > 90) return null;
        const east = lonToE(xy[0]), north = latToN(xy[1]);
        if (!Number.isFinite(east) || !Number.isFinite(north)) return null;
        points.push({ e: east, n: north });
      }
      if (points.length < 4) return null;
      const first = points[0], last = points[points.length - 1];
      if (Math.hypot(first.e - last.e, first.n - last.n) > 0.01) return null;
      const distinct = new Set(points.slice(0, -1).map(p => p.e.toFixed(3) + ',' + p.n.toFixed(3)));
      if (distinct.size < 3) return null;
      let twiceArea = 0;
      for (let i = 0; i + 1 < points.length; i++)
        twiceArea += points[i].e * points[i + 1].n - points[i + 1].e * points[i].n;
      return Math.abs(twiceArea) > 0.02 ? points : null;
    });
    if (!rings.length || rings.some(ring => !ring)) {
      geoAggregateStatus.textContent = 'Geometria WKT jest niepoprawna: pierścienie muszą być zamknięte i mieć co najmniej trzy różne punkty. Granica nie została zapisana.';
      return;
    }
    const sendRing = (ring, obstacle) => {
      const coords = ring.map(p => p.e.toFixed(3) + ',' + p.n.toFixed(3)).join(';');
      transport.send((obstacle ? 'boundary.obstacleFromMapPoints|' : 'boundary.fromMapPoints|') + coords);
    };
    askReplaceOuter(() => {
      sendRing(rings[0], false);
      for (const hole of rings.slice(1)) sendRing(hole, true);
      geoAggregateStatus.textContent = 'Wysłano polecenia zapisu wybranej części: obrys zewnętrzny (' + rings[0].length + ' punktów) oraz ' + (rings.length - 1) + ' granic wewnętrznych. Czekaj na potwierdzenie zapisu w AgOpenWeb. Pozostałe części MULTIPOLYGON wymagają osobnych pól.';
    });
  });
  close.addEventListener('pointerdown', e => {
    e.stopPropagation();
    if (magnumOnly) window.close();
    else panel.hidden = true;
  });
  const put = (id, value, digits = 0) => {
    const el = document.getElementById(id);
    el.textContent = value == null ? '—' : (typeof value === 'number' ? value.toFixed(digits) : value);
  };
  function draw(history) {
    const canvas = document.getElementById('mag-chart');
    const ctx = canvas.getContext('2d');
    const samples = history || [];
    const mode = document.getElementById('mag-chart-parameter')?.value || 'engine';
    ctx.clearRect(0, 0, canvas.width, canvas.height);
    const pad = 22, width = canvas.width - 2 * pad, height = canvas.height - 2 * pad;
    ctx.strokeStyle = '#667482';
    ctx.lineWidth = 1;
    ctx.beginPath();
    ctx.moveTo(pad, pad);
    ctx.lineTo(pad, canvas.height - pad);
    ctx.lineTo(canvas.width - pad, canvas.height - pad);
    ctx.stroke();

    const definitions = mode === 'engine'
      ? [{ key: 'engineTemperatureC', label: 'Temp. silnika °C', color: '#f0a34a' }, { key: 'engineRpm', label: 'Obroty rpm', color: '#62c6e8' }]
      : mode === 'voltage'
        ? [{ key: 'batteryVoltage', label: 'Napięcie V', color: '#8fd18a' }]
        : mode === 'fuel'
          ? [{ key: 'fuelLevelPercent', label: 'Paliwo %', color: '#e5c65c' }]
          : [{ key: 'transmissionTemperatureC', label: 'Temp. skrzyni °C', color: '#bd91e8' }];

    let plotted = 0;
    for (const definition of definitions) {
      const points = samples.map((sample, index) => ({ index, value: sample[definition.key] }))
        .filter(point => Number.isFinite(point.value));
      if (points.length < 2) continue;
      let min = Math.min(...points.map(point => point.value));
      let max = Math.max(...points.map(point => point.value));
      const rangeMin = min, rangeMax = max;
      if (min === max) { min -= 1; max += 1; }
      const margin = (max - min) * 0.08;
      min -= margin; max += margin;
      ctx.strokeStyle = definition.color;
      ctx.lineWidth = 2;
      ctx.beginPath();
      points.forEach((point, index) => {
        const x = pad + point.index * width / Math.max(1, samples.length - 1);
        const y = canvas.height - pad - (point.value - min) / (max - min) * height;
        if (index === 0) ctx.moveTo(x, y); else ctx.lineTo(x, y);
      });
      ctx.stroke();
      const legendX = pad + plotted * 170;
      ctx.fillStyle = definition.color;
      ctx.fillRect(legendX, 5, 12, 3);
      ctx.font = '11px system-ui';
      ctx.fillText(definition.label + ' ' + rangeMin.toFixed(1) + '–' + rangeMax.toFixed(1), legendX + 17, 11);
      plotted++;
    }
    const status = document.getElementById('mag-chart-status');
    if (status) status.textContent = plotted
      ? 'Próbki w buforze: ' + samples.length + ' · wykres odświeżany na żywo.'
      : 'Brak wystarczających próbek dla wybranego parametru.';
  }
  document.getElementById('mag-chart-parameter')?.addEventListener('change', () => {
    fetch('/api/magnum', { cache: 'no-store' }).then(response => response.ok ? response.json() : null)
      .then(data => { if (data) draw(data.history); }).catch(() => {});
  });

  async function refreshMagnumPorts() {
    if (!magPortSelect || !magConnectButton) return;
    try {
      const response = await fetch('/api/magnum/ports', { cache: 'no-store' });
      if (!response.ok) throw new Error('HTTP ' + response.status);
      const data = await response.json();
      magSelectedPort = data.selectedPort || null;
      const previousChoice = magPortSelect.value;
      magPortSelect.replaceChildren(new Option('Wybierz port…', ''));
      for (const port of data.ports || [])
        magPortSelect.append(new Option(port, port));
      magPortSelect.value = (data.ports || []).includes(previousChoice)
        ? previousChoice
        : (data.ports || []).includes(magSelectedPort) ? magSelectedPort : '';
      magPortSelect.disabled = !data.available;
      magConnectButton.disabled = !data.available || (!magPortSelect.value && !magSelectedPort);
      magConnectButton.textContent = magSelectedPort && (!magPortSelect.value || magPortSelect.value === magSelectedPort)
        ? 'Rozłącz' : 'Połącz';
      if (!data.available)
        magPortSelect.title = 'Wybór portu jest dostępny tylko w aplikacji desktopowej.';
      else
        magPortSelect.title = '';
    } catch (error) {
      const link = document.getElementById('mag-link');
      link.textContent = 'Nie można pobrać listy portów: ' + error.message;
    }
  }

  async function changeMagnumConnection() {
    const samePort = magSelectedPort && (!magPortSelect?.value || magPortSelect.value === magSelectedPort);
    const url = samePort ? '/api/magnum/disconnect' : '/api/magnum/connect';
    const options = samePort ? { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{}' } : {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ portName: magPortSelect?.value || '' })
    };
    magConnectButton.disabled = true;
    try {
      const response = await fetch(url, options);
      const data = await response.json();
      if (!response.ok) throw new Error(data.error || 'Nie udało się zmienić połączenia.');
      const link = document.getElementById('mag-link');
      link.textContent = data.message || 'Zmieniono ustawienia połączenia.';
      link.className = 'mag-link offline';
      await refreshMagnumPorts();
    } catch (error) {
      const link = document.getElementById('mag-link');
      link.textContent = error.message;
      link.className = 'mag-link offline';
      await refreshMagnumPorts();
    }
  }

  magConnectButton?.addEventListener('click', changeMagnumConnection);
  magRefreshPortsButton?.addEventListener('click', refreshMagnumPorts);
  magPortSelect?.addEventListener('change', refreshMagnumPorts);

  function loadMagnumAlarmSettings() {
    try {
      const saved = JSON.parse(localStorage.getItem('agopenweb.magnum.alarms') || '{}');
      for (const item of Object.values(magAlarmControls)) {
        const enabled = document.getElementById(item.enabled);
        const limit = document.getElementById(item.limit);
        if (typeof saved[item.key]?.enabled === 'boolean') enabled.checked = saved[item.key].enabled;
        const savedLimit = Number(saved[item.key]?.limit);
        if (Number.isFinite(savedLimit)) {
          const min = Number(limit.min), max = Number(limit.max);
          limit.value = String(Math.min(max, Math.max(min, savedLimit)));
        }
      }
    } catch { /* use safe defaults when browser storage is unavailable */ }
  }

  function saveMagnumAlarmSettings() {
    const saved = {};
    for (const item of Object.values(magAlarmControls)) {
      const input = document.getElementById(item.limit);
      const min = Number(input.min), max = Number(input.max);
      const entered = Number(input.value);
      const limit = Math.min(max, Math.max(min, Number.isFinite(entered) ? entered : Number(input.defaultValue)));
      input.value = String(limit);
      saved[item.key] = {
        enabled: document.getElementById(item.enabled).checked,
        limit
      };
    }
    try { localStorage.setItem('agopenweb.magnum.alarms', JSON.stringify(saved)); } catch { /* optional preference */ }
    evaluateMagnumAlarms();
  }

  function evaluateMagnumAlarms() {
    const status = document.getElementById('mag-alarm-status');
    const acknowledge = document.getElementById('mag-alarm-ack');
    if (!status || !acknowledge) return;
    const fresh = !!magLatestTelemetry && Number.isFinite(magTelemetryAgeAtFetchMs)
      && magTelemetryAgeAtFetchMs + (performance.now() - magTelemetryFetchedAt) <= 3000;
    if (!fresh) {
      status.textContent = 'Brak świeżych danych — alarmy wstrzymane';
      status.className = '';
      acknowledge.disabled = true;
      return;
    }

    const t = magLatestTelemetry;
    let next = null;
    const engine = magAlarmControls.engine;
    const voltage = magAlarmControls.voltage;
    const fuel = magAlarmControls.fuel;
    if (document.getElementById(engine.enabled).checked && Number.isFinite(t.engineTemperatureC)
      && t.engineTemperatureC > Number(document.getElementById(engine.limit).value))
      next = 'WYSOKA TEMPERATURA SILNIKA';
    if (!next && document.getElementById(voltage.enabled).checked && Number.isFinite(t.batteryVoltage)
      && t.batteryVoltage < Number(document.getElementById(voltage.limit).value))
      next = 'NISKIE NAPIĘCIE INSTALACJI';
    if (!next && document.getElementById(fuel.enabled).checked && Number.isFinite(t.fuelLevelPercent)
      && t.fuelLevelPercent < Number(document.getElementById(fuel.limit).value))
      next = 'NISKI POZIOM PALIWA';

    if (!next) {
      magCurrentAlarm = null;
      magAlarmAcknowledged = false;
      status.textContent = 'Brak aktywnego alarmu';
      status.className = '';
      acknowledge.disabled = true;
      return;
    }
    if (magCurrentAlarm !== next) {
      magCurrentAlarm = next;
      magAlarmAcknowledged = false;
    }
    status.textContent = (magAlarmAcknowledged ? 'Potwierdzono: ' : 'ALARM: ') + magCurrentAlarm;
    status.className = magAlarmAcknowledged ? 'alarm-acknowledged' : 'alarm-active';
    acknowledge.disabled = magAlarmAcknowledged;
  }

  for (const item of Object.values(magAlarmControls)) {
    document.getElementById(item.enabled)?.addEventListener('change', saveMagnumAlarmSettings);
    document.getElementById(item.limit)?.addEventListener('change', saveMagnumAlarmSettings);
  }
  document.getElementById('mag-alarm-ack')?.addEventListener('click', () => {
    if (!magCurrentAlarm) return;
    magAlarmAcknowledged = true;
    evaluateMagnumAlarms();
  });
  document.getElementById('mag-export')?.addEventListener('click', async () => {
    const button = document.getElementById('mag-export');
    button.disabled = true;
    try {
      const response = await fetch('/api/magnum/export', { cache: 'no-store' });
      if (!response.ok) throw new Error('HTTP ' + response.status);
      const csv = await response.blob();
      const url = URL.createObjectURL(csv);
      const link = document.createElement('a');
      link.href = url;
      link.download = 'MagnumMonitorTelemetry.csv';
      document.body.append(link);
      link.click();
      link.remove();
      window.setTimeout(() => URL.revokeObjectURL(url), 1000);
    } catch (error) {
      document.getElementById('mag-updated').textContent = 'Eksport CSV nieudany: ' + error.message;
    } finally { button.disabled = false; }
  });
  loadMagnumAlarmSettings();

  async function refresh() {
    try {
      const response = await fetch('/api/magnum', { cache: 'no-store' });
      if (!response.ok) throw new Error('HTTP ' + response.status);
      const data = await response.json(), t = data.latest;
      magLatestTelemetry = t;
      magTelemetryAgeAtFetchMs = Number.isFinite(data.latestAgeMilliseconds)
        ? Math.max(0, data.latestAgeMilliseconds) : Infinity;
      magTelemetryFetchedAt = performance.now();
      const link = document.getElementById('mag-link');
      link.textContent = data.connected ? 'Adapter USB połączony'
        : data.serialConnected ? 'POŁĄCZONO — BRAK ŚWIEŻYCH DANYCH'
          : data.connectionError ? 'BŁĄD ADAPTERA: ' + data.connectionError
            : (magSelectedPort ? 'Łączenie / oczekiwanie na dane z portu ' + magSelectedPort
              : (t ? 'Brak świeżych danych z adaptera' : 'Wybierz port USB/COM, aby połączyć adapter.'));
      link.className = 'mag-link ' + (data.connected ? 'online' : 'offline');
      put('mag-rpm', data.connected ? t?.engineRpm : null);
      put('mag-engine', data.connected ? t?.engineTemperatureC : null, 1);
      put('mag-voltage', data.connected ? t?.batteryVoltage : null, 1);
      put('mag-fuel', data.connected ? t?.fuelLevelPercent : null, 0);
      put('mag-oil', !data.connected || t?.oilPressureSwitchOn == null ? null : (t.oilPressureSwitchOn ? 'WŁ.' : 'WYŁ.'));
      put('mag-oil-state', !data.connected ? 'brak świeżego odczytu' : t?.oilPressureSwitchOn == null ? 'brak sygnału' : 'stan przełącznika');
      put('mag-trans', data.connected ? t?.transmissionTemperatureC : null, 1);
      put('mag-hours', Number.isFinite(data.engineHours) ? data.engineHours.toFixed(2).replace('.', ',') : '0,00');
      document.getElementById('mag-updated').textContent = t?.receivedAtUtc
        ? 'Ostatni odczyt: ' + new Date(t.receivedAtUtc).toLocaleTimeString() + (data.connected ? '' : ' (STARE)')
        : 'Oczekiwanie na pierwszy odczyt…';
      if (data.persistenceError) document.getElementById('mag-updated').textContent += ' · Błąd zapisu historii: ' + data.persistenceError;
      draw(data.history);
      evaluateMagnumAlarms();
    } catch (error) {
      const link = document.getElementById('mag-link');
      link.textContent = 'Nie można pobrać danych: ' + error.message;
      link.className = 'mag-link offline';
    }
  }

  let agroTreatmentRecords = [];
  let agroTrackSelectedRecord = null;
  let agroTrackOverlap = null;
  let agroTrackSelectionVersion = 0;
  let agroTrackDistanceMetres = 0;

  async function refreshAgroTreatments() {
    try {
      const response = await fetch('/api/agrochem/treatments', { cache: 'no-store' });
      if (!response.ok) throw new Error('HTTP ' + response.status);
      const records = await response.json();
      agroTreatmentRecords = Array.isArray(records) ? records : [];
      const status = document.getElementById('ag-treatment-status');
      if (status) status.textContent = 'Ewidencja zabiegów: ' + records.length + ' zapisanych';
      const list = document.getElementById('ag-treatment-list');
      if (list) {
        list.replaceChildren();
        for (const record of records.slice().reverse().slice(0, 8)) {
          const item = document.createElement('article');
          item.className = 'ag-treatment-item';
          const title = document.createElement('strong');
          title.textContent = [record.product, record.fieldName].filter(Boolean).join(' — ');
          const detail = document.createElement('small');
          const date = record.appliedAt ? new Date(record.appliedAt).toLocaleDateString() : '—';
          detail.textContent = date + ' · ' + (record.crop || '—') + ' · ' + (record.areaHa ?? '—') + ' ha · ' + (record.dosePerHa ?? '—') + ' ' + (record.doseUnit || '')
            + (record.coverageAreaHa == null ? '' : ' · pokrycie GPS: ' + Number(record.coverageAreaHa).toFixed(3) + ' ha')
            + (record.coverageTrackPoints?.length ? ' · ślad GPS: ' + record.coverageTrackPoints.length + ' pkt' : '')
            + (record.coverageTrackPointsTruncated ? ' · ślad ucięty — analiza częściowa' : '');
          const state = document.createElement('span');
          state.textContent = 'Etykieta: ' + (record.labelVerification || 'NOT_VERIFIED');
          item.append(title, detail, state);
          list.append(item);
        }
        if (!records.length) {
          const empty = document.createElement('small');
          empty.textContent = 'Brak zapisanych zabiegów.';
          list.append(empty);
        }
      }
      if (!document.getElementById('ag-track-viewer')?.hidden) renderAgroTrackRecords();
    } catch (error) {
      const status = document.getElementById('ag-treatment-status');
      if (status) status.textContent = 'Nie można odczytać ewidencji: ' + error.message;
    }
  }
  const agTrackViewer = document.getElementById('ag-track-viewer');
  const agTrackRecords = document.getElementById('ag-track-records');
  const agTrackCanvas = document.getElementById('ag-track-canvas');
  const agTrackDetails = document.getElementById('ag-track-details');
  const agTrackField = document.getElementById('ag-track-field-filter');
  const agTrackSearch = document.getElementById('ag-track-search');
  const agTrackFrom = document.getElementById('ag-track-from');
  const agTrackTo = document.getElementById('ag-track-to');
  const agTrackOverlapToggle = document.getElementById('ag-track-show-overlap');
  const agTrackExport = document.getElementById('ag-track-export');

  function normalizeAgroTrackSearch(value) {
    return String(value ?? '').normalize('NFD').replace(/[\u0300-\u036f]/g, '').toLocaleLowerCase();
  }

  function agroTrackPoints(record) {
    return Array.isArray(record?.coverageTrackPoints) ? record.coverageTrackPoints.filter(point =>
      Number.isFinite(Number(point?.easting)) && Number.isFinite(Number(point?.northing))) : [];
  }

  function agroTrackDistance(points) {
    let distance = 0;
    let previous = null;
    for (const point of points) {
      if (point.startsNewSegment) previous = null;
      if (previous) distance += Math.hypot(Number(point.easting) - Number(previous.easting),
        Number(point.northing) - Number(previous.northing));
      previous = point;
    }
    return distance;
  }

  function clearAgroTrackSelection(message = 'Wybierz zapisany zabieg ze śladem GPS.') {
    ++agroTrackSelectionVersion;
    agroTrackSelectedRecord = null;
    agroTrackOverlap = null;
    agroTrackDistanceMetres = 0;
    if (agTrackDetails) agTrackDetails.textContent = message;
    if (agTrackExport) agTrackExport.disabled = true;
    drawAgroTrack();
  }

  function renderAgroTrackRecords() {
    if (!agTrackRecords || !agTrackField) return;
    const currentField = agTrackField.value;
    const fields = [...new Set(agroTreatmentRecords.map(record => String(record.fieldName || '').trim()).filter(Boolean))]
      .sort((a, b) => a.localeCompare(b, 'pl', { sensitivity: 'base' }));
    agTrackField.replaceChildren();
    const allFields = document.createElement('option');
    allFields.value = '';
    allFields.textContent = 'Wszystkie pola';
    agTrackField.append(allFields);
    for (const field of fields) {
      const option = document.createElement('option');
      option.value = field;
      option.textContent = field;
      agTrackField.append(option);
    }
    agTrackField.value = fields.includes(currentField) ? currentField : '';

    const query = normalizeAgroTrackSearch(agTrackSearch?.value || '');
    const from = agTrackFrom?.value || '';
    const to = agTrackTo?.value || '';
    agTrackRecords.replaceChildren();
    if (from && to && from > to) {
      agTrackRecords.textContent = 'Data „Od” jest późniejsza niż data „Do”.';
      clearAgroTrackSelection('Nieprawidłowy zakres dat.');
      return;
    }

    const matches = agroTreatmentRecords.filter(record => {
      const field = String(record.fieldName || '');
      if (agTrackField.value && field !== agTrackField.value) return false;
      const date = String(record.appliedAt || '').slice(0, 10);
      if (from && date && date < from) return false;
      if (to && date && date > to) return false;
      const searchable = normalizeAgroTrackSearch([record.fieldName, record.product, record.crop, record.target].join(' '));
      return !query || searchable.includes(query);
    });
    const count = document.createElement('small');
    count.textContent = 'Wyniki: ' + matches.length + ' · ze śladem GPS: ' +
      matches.filter(record => agroTrackPoints(record).length > 1).length;
    agTrackRecords.append(count);

    for (const record of matches) {
      const points = agroTrackPoints(record);
      const button = document.createElement('button');
      button.type = 'button';
      button.className = 'ag-track-record' + (record === agroTrackSelectedRecord ? ' selected' : '');
      const title = document.createElement('strong');
      title.textContent = [record.product, record.fieldName].filter(Boolean).join(' — ') || 'Zabieg bez nazwy';
      const detail = document.createElement('small');
      const date = record.appliedAt ? new Date(record.appliedAt).toLocaleString() : '—';
      detail.textContent = date + ' · ' + (record.crop || '—') + ' · ' +
        (points.length ? points.length + ' pkt GPS' : 'brak śladu GPS') +
        (record.coverageAreaHa == null ? '' : ' · ' + Number(record.coverageAreaHa).toFixed(3) + ' ha');
      button.append(title, detail);
      button.addEventListener('click', () => selectAgroTrackRecord(record));
      agTrackRecords.append(button);
    }
    if (!matches.length) {
      const empty = document.createElement('small');
      empty.textContent = 'Brak zabiegów spełniających filtry.';
      agTrackRecords.append(empty);
      clearAgroTrackSelection('Brak zabiegów spełniających wybrane filtry.');
    } else if (agroTrackSelectedRecord && !matches.includes(agroTrackSelectedRecord)) {
      clearAgroTrackSelection('Wybrany zabieg nie spełnia już filtrów.');
    } else if (!agroTrackSelectedRecord) {
      const firstWithTrack = matches.find(record => agroTrackPoints(record).length > 1) || matches[0];
      selectAgroTrackRecord(firstWithTrack);
    }
  }

  async function selectAgroTrackRecord(record) {
    const version = ++agroTrackSelectionVersion;
    agroTrackSelectedRecord = record;
    agroTrackOverlap = null;
    const points = agroTrackPoints(record);
    agroTrackDistanceMetres = agroTrackDistance(points);
    if (agTrackExport) agTrackExport.disabled = points.length < 2;
    if (agTrackDetails) {
      agTrackDetails.textContent = 'Obliczam dane śladu GPS…';
    }
    renderAgroTrackRecordsSelection();
    if (points.length < 2) {
      if (agTrackDetails) agTrackDetails.textContent = 'Ten zabieg nie ma co najmniej dwóch poprawnych punktów śladu GPS.';
      drawAgroTrack();
      return;
    }
    drawAgroTrack();
    if (!(Number(record.effectiveSprayWidthMetres) > 0)) {
      if (agTrackDetails) agTrackDetails.textContent = 'Punkty śladu: ' + points.length +
        ' · dystans: ' + agroTrackDistanceMetres.toFixed(0) + ' m · brak prawidłowej szerokości roboczej do analizy nakładek.';
      return;
    }
    try {
      const response = await fetch('/api/agrochem/gps-overlap', {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ points, effectiveSprayWidthMetres: Number(record.effectiveSprayWidthMetres) })
      });
      const data = await response.json();
      if (version !== agroTrackSelectionVersion || record !== agroTrackSelectedRecord) return;
      if (!response.ok) throw new Error(data.error || 'HTTP ' + response.status);
      agroTrackOverlap = data;
      if (agTrackDetails) {
        const segments = points.filter(point => point.startsNewSegment).length || 1;
        agTrackDetails.textContent = (record.appliedAt ? new Date(record.appliedAt).toLocaleString() : '—') +
          ' · Pole: ' + (record.fieldName || '—') + ' · Uprawa: ' + (record.crop || '—') +
          ' · Preparat: ' + (record.product || '—') + ' · Cel: ' + (record.target || '—') +
          '\\nPunkty GPS: ' + points.length + ' · Odcinki: ' + segments +
          ' · Dystans: ' + agroTrackDistanceMetres.toFixed(0) + ' m · Pokrycie: ' +
          (record.coverageAreaHa == null ? '—' : Number(record.coverageAreaHa).toFixed(3) + ' ha') +
          ' · Etykieta: ' + (record.labelVerification || 'NOT_VERIFIED') +
          (record.coverageTrackPointsTruncated ? '\\nUwaga: zapisany ślad jest ucięty do limitu punktów.' : '') +
          (data.hasPotentialOverlap
            ? '\\nMożliwe nakładki: ' + data.potentialOverlapPairs + ' par · maks. szacowana szerokość: ' +
              Number(data.maximumPotentialOverlapWidthMetres).toFixed(1) + ' m.'
            : '\\nNie wykryto długich, równoległych odcinków sugerujących nakładanie.') +
          '\\nTo diagnostyka geometrii trasy, nie dowód przepływu cieczy ani wykonania oprysku.';
      }
      drawAgroTrack();
      renderAgroTrackRecordsSelection();
    } catch (error) {
      if (version !== agroTrackSelectionVersion) return;
      if (agTrackDetails) agTrackDetails.textContent = 'Analiza nakładek niedostępna: ' + error.message +
        '\\nŚlad pozostaje dostępny do podglądu; nie zmienia to zapisanej powierzchni pokrycia.';
    }
  }

  function renderAgroTrackRecordsSelection() {
    if (!agTrackRecords) return;
    for (const button of agTrackRecords.querySelectorAll('.ag-track-record')) {
      const index = [...agTrackRecords.querySelectorAll('.ag-track-record')].indexOf(button);
      const selectedRecord = agTrackRecordAtVisibleIndex(index);
      button.classList.toggle('selected', selectedRecord === agroTrackSelectedRecord);
    }
  }

  function agTrackRecordAtVisibleIndex(index) {
    const field = agTrackField?.value || '';
    const query = normalizeAgroTrackSearch(agTrackSearch?.value || '');
    const from = agTrackFrom?.value || '';
    const to = agTrackTo?.value || '';
    const matches = agroTreatmentRecords.filter(record => {
      const recordField = String(record.fieldName || '');
      if (field && recordField !== field) return false;
      const date = String(record.appliedAt || '').slice(0, 10);
      if (from && date && date < from) return false;
      if (to && date && date > to) return false;
      const searchable = normalizeAgroTrackSearch([record.fieldName, record.product, record.crop, record.target].join(' '));
      return !query || searchable.includes(query);
    });
    return matches[index];
  }

  function drawAgroTrack() {
    if (!agTrackCanvas) return;
    const width = agTrackCanvas.clientWidth;
    const height = agTrackCanvas.clientHeight;
    if (width < 10 || height < 10) return;
    const ratio = Math.max(1, window.devicePixelRatio || 1);
    agTrackCanvas.width = Math.round(width * ratio);
    agTrackCanvas.height = Math.round(height * ratio);
    const ctx = agTrackCanvas.getContext('2d');
    if (!ctx) return;
    ctx.setTransform(ratio, 0, 0, ratio, 0, 0);
    ctx.clearRect(0, 0, width, height);
    ctx.fillStyle = '#111922';
    ctx.fillRect(0, 0, width, height);
    ctx.strokeStyle = '#253342';
    ctx.lineWidth = 1;
    for (let i = 1; i < 10; i++) {
      const x = width * i / 10, y = height * i / 10;
      ctx.beginPath(); ctx.moveTo(x, 0); ctx.lineTo(x, height); ctx.stroke();
      ctx.beginPath(); ctx.moveTo(0, y); ctx.lineTo(width, y); ctx.stroke();
    }
    const points = agroTrackPoints(agroTrackSelectedRecord);
    if (points.length < 2) {
      ctx.fillStyle = '#c1cbd5';
      ctx.font = '12px system-ui';
      ctx.textAlign = 'center';
      ctx.fillText('Wybierz zabieg zawierający co najmniej dwa punkty GPS', width / 2, height / 2);
      return;
    }
    let minE = Math.min(...points.map(point => Number(point.easting)));
    let maxE = Math.max(...points.map(point => Number(point.easting)));
    let minN = Math.min(...points.map(point => Number(point.northing)));
    let maxN = Math.max(...points.map(point => Number(point.northing)));
    const rangeE = Math.max(2, maxE - minE);
    const rangeN = Math.max(2, maxN - minN);
    const margin = 30;
    const scale = Math.min((width - margin * 2) / rangeE, (height - margin * 2) / rangeN);
    const drawWidth = rangeE * scale;
    const drawHeight = rangeN * scale;
    const offsetX = (width - drawWidth) / 2;
    const offsetY = (height - drawHeight) / 2;
    const px = point => offsetX + (Number(point.easting) - minE) * scale;
    const py = point => height - offsetY - (Number(point.northing) - minN) * scale;

    ctx.strokeStyle = '#54a9f5';
    ctx.lineWidth = 3;
    ctx.lineJoin = 'round';
    ctx.lineCap = 'round';
    let open = false;
    ctx.beginPath();
    for (const point of points) {
      if (point.startsNewSegment || !open) {
        if (open) ctx.stroke();
        ctx.beginPath();
        ctx.moveTo(px(point), py(point));
        open = true;
      } else ctx.lineTo(px(point), py(point));
    }
    if (open) ctx.stroke();

    if (agTrackOverlapToggle?.checked && agroTrackOverlap?.potentialSegments?.length) {
      ctx.strokeStyle = '#ff8b38';
      ctx.lineWidth = 6;
      ctx.lineCap = 'round';
      for (const segment of agroTrackOverlap.potentialSegments) {
        ctx.beginPath();
        ctx.moveTo(offsetX + (segment.startEasting - minE) * scale,
          height - offsetY - (segment.startNorthing - minN) * scale);
        ctx.lineTo(offsetX + (segment.endEasting - minE) * scale,
          height - offsetY - (segment.endNorthing - minN) * scale);
        ctx.stroke();
      }
    }
    const first = points[0], last = points[points.length - 1];
    ctx.fillStyle = '#60d394'; ctx.beginPath(); ctx.arc(px(first), py(first), 5, 0, Math.PI * 2); ctx.fill();
    ctx.fillStyle = '#f2f4f7'; ctx.beginPath(); ctx.arc(px(last), py(last), 5, 0, Math.PI * 2); ctx.fill();
    ctx.fillStyle = '#c1cbd5'; ctx.font = '10px system-ui'; ctx.textAlign = 'left';
    ctx.fillText('E: ' + minE.toFixed(1) + '–' + maxE.toFixed(1) + ' m', 7, height - 7);
    ctx.textAlign = 'right';
    ctx.fillText('N: ' + minN.toFixed(1) + '–' + maxN.toFixed(1) + ' m', width - 7, height - 7);
  }

  function exportAgroTrackCsv() {
    const points = agroTrackPoints(agroTrackSelectedRecord);
    if (points.length < 2) return;
    const safeCell = value => '"' + String(value ?? '').replace(/"/g, '""') + '"';
    const rows = [
      ['Index', 'Easting_local_m', 'Northing_local_m', 'Nowy_odcinek', 'Informacja'].map(safeCell).join(';')
    ];
    points.forEach((point, index) => rows.push([
      String(index + 1), Number(point.easting).toString(), Number(point.northing).toString(),
      point.startsNewSegment ? 'TAK' : 'NIE',
      'Lokalny ślad przejazdu GPS; nie jest współrzędną WGS84 ani dowodem opryskania'
    ].map(safeCell).join(';')));
    const blob = new Blob(['\\uFEFF' + rows.join('\\r\\n')], { type: 'text/csv;charset=utf-8' });
    const url = URL.createObjectURL(blob);
    const link = document.createElement('a');
    const date = agroTrackSelectedRecord?.appliedAt ? String(agroTrackSelectedRecord.appliedAt).slice(0, 10) : 'zabieg';
    link.href = url;
    link.download = 'AgroChem_slad_GPS_' + date + '.csv';
    document.body.append(link); link.click(); link.remove();
    window.setTimeout(() => URL.revokeObjectURL(url), 1000);
  }

  document.getElementById('ag-track-open')?.addEventListener('click', () => {
    if (!agTrackViewer) return;
    agTrackViewer.hidden = false;
    renderAgroTrackRecords();
    agTrackViewer.scrollIntoView({ block: 'nearest', behavior: 'smooth' });
    drawAgroTrack();
  });
  document.getElementById('ag-track-close')?.addEventListener('click', () => {
    if (agTrackViewer) agTrackViewer.hidden = true;
  });
  [agTrackSearch, agTrackField, agTrackFrom, agTrackTo].forEach(element => {
    element?.addEventListener(element === agTrackSearch ? 'input' : 'change', renderAgroTrackRecords);
  });
  document.getElementById('ag-track-clear')?.addEventListener('click', () => {
    if (agTrackSearch) agTrackSearch.value = '';
    if (agTrackField) agTrackField.value = '';
    if (agTrackFrom) agTrackFrom.value = '';
    if (agTrackTo) agTrackTo.value = '';
    renderAgroTrackRecords();
  });
  agTrackOverlapToggle?.addEventListener('change', drawAgroTrack);
  agTrackExport?.addEventListener('click', exportAgroTrackCsv);
  window.addEventListener('resize', () => {
    if (!agTrackViewer?.hidden) drawAgroTrack();
  });

  document.getElementById('ag-export-treatments')?.addEventListener('click', async () => {
    const button = document.getElementById('ag-export-treatments');
    button.disabled = true;
    try {
  const response = await fetch('/api/agrochem/treatments/export.csv', { cache: 'no-store' });
  if (!response.ok) throw new Error('HTTP ' + response.status);
  const blob = await response.blob();
  const url = URL.createObjectURL(blob);
  const link = document.createElement('a');
  link.href = url;
  link.download = 'AgroChem_Ewidencja_Zabiegow.csv';
  document.body.append(link);
  link.click();
  link.remove();
  window.setTimeout(() => URL.revokeObjectURL(url), 1000);
    } catch (error) {
  const status = document.getElementById('ag-treatment-status');
  if (status) status.textContent = 'Eksport ewidencji nieudany: ' + error.message;
    } finally { button.disabled = false; }
  });
  document.getElementById('ag-export-treatments-xlsx')?.addEventListener('click', async () => {
    const button = document.getElementById('ag-export-treatments-xlsx');
    button.disabled = true;
    try {
  const response = await fetch('/api/agrochem/treatments/export.xlsx', { cache: 'no-store' });
  if (!response.ok) throw new Error('HTTP ' + response.status);
  const blob = await response.blob();
  const url = URL.createObjectURL(blob);
  const link = document.createElement('a');
  link.href = url;
  link.download = 'AgroChem_Ewidencja_Zabiegow.xlsx';
  document.body.append(link);
  link.click();
  link.remove();
  window.setTimeout(() => URL.revokeObjectURL(url), 1000);
    } catch (error) {
  const status = document.getElementById('ag-treatment-status');
  if (status) status.textContent = 'Eksport XLSX nieudany: ' + error.message;
    } finally { button.disabled = false; }
  });
  refreshAgroTreatments();
  let agroProductNames = [];
  let agroCropProductNames = null;
  let agroCropTargets = [];
  let agroSuggestionRequest = 0;
  async function refreshAgroProducts() {
    try {
      const response = await fetch('/api/agrochem/products', { cache: 'no-store' });
      if (!response.ok) throw new Error('HTTP ' + response.status);
      agroProductNames = await response.json();
      updateAgroProductSuggestions();
    } catch { /* product entry remains available without suggestions */ }
  }
  function replaceDatalistOptions(listId, values) {
    const list = document.getElementById(listId);
    if (!list) return;
    list.replaceChildren(...values.map(value => {
      const option = document.createElement('option'); option.value = value; return option;
    }));
  }
  function updateAgroProductSuggestions() {
    const input = document.getElementById('ag-product');
    if (!input) return;
    const query = input.value.trim().toLocaleLowerCase('pl');
    const names = agroCropProductNames || agroProductNames;
    const matches = query.length
      ? names.filter(name => name.toLocaleLowerCase('pl').startsWith(query)).slice(0, 30)
      : [];
    replaceDatalistOptions('ag-product-options', matches);
  }
  function updateAgroTargetSuggestions() {
    const input = document.getElementById('ag-target');
    if (!input) return;
    const query = input.value.trim().toLocaleLowerCase('pl');
    const matches = query.length
      ? agroCropTargets.filter(name => name.toLocaleLowerCase('pl').includes(query)).slice(0, 30)
      : agroCropTargets.slice(0, 30);
    replaceDatalistOptions('ag-target-options', matches);
  }
  async function refreshAgroCropSuggestions() {
    const crop = document.getElementById('ag-crop')?.value || '';
    const requestId = ++agroSuggestionRequest;
    if (!crop) { agroCropProductNames = null; agroCropTargets = []; return; }
    try {
      const response = await fetch('/api/agrochem/search-mrirw-use', {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ query: crop }), cache: 'no-store'
      });
      if (!response.ok) throw new Error('HTTP ' + response.status);
      const data = await response.json();
      if (requestId !== agroSuggestionRequest) return;
      const normalize = value => String(value || '').normalize('NFD')
        .replace(/[\u0300-\u036f]/g, '').toLocaleLowerCase('pl');
      const cropKey = normalize(crop);
      const records = (data.matches || []).filter(item => normalize(item.crop).includes(cropKey));
      agroCropProductNames = [...new Set(records.map(item => item.productName).filter(Boolean))];
      agroCropTargets = [...new Set(records.map(item => item.target).filter(Boolean))];
      updateAgroProductSuggestions();
      updateAgroTargetSuggestions();
    } catch {
      if (requestId !== agroSuggestionRequest) return;
      agroCropProductNames = null;
      agroCropTargets = [];
      updateAgroProductSuggestions();
      updateAgroTargetSuggestions();
    }
  }
  document.getElementById('ag-product')?.addEventListener('focus', refreshAgroProducts);
  document.getElementById('ag-product')?.addEventListener('input', updateAgroProductSuggestions);
  document.getElementById('ag-target')?.addEventListener('input', updateAgroTargetSuggestions);
  document.getElementById('ag-crop')?.addEventListener('change', refreshAgroCropSuggestions);
  refreshAgroCropSuggestions();
  document.getElementById('ag-import-labels')?.addEventListener('click', () => document.getElementById('ag-label-file')?.click());
  document.getElementById('ag-inspect-mrirw')?.addEventListener('click', () => document.getElementById('ag-mrirw-file')?.click());
  document.getElementById('ag-mrirw-file')?.addEventListener('change', async event => {
    const file = event.target.files?.[0];
    if (!file) return;
    const status = document.getElementById('ag-mrirw-preview');
    status.textContent = 'Odczytuję strukturę XLSX…';
    try {
      if (file.size > 5 * 1024 * 1024) throw new Error('Plik przekracza limit 5 MB.');
      const bytes = new Uint8Array(await file.arrayBuffer());
      let binary = '';
      for (let offset = 0; offset < bytes.length; offset += 0x8000)
        binary += String.fromCharCode(...bytes.subarray(offset, Math.min(offset + 0x8000, bytes.length)));
      const response = await fetch('/api/agrochem/inspect-mrirw-xlsx', {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ fileName: file.name, base64: btoa(binary) })
      });
      const data = await response.json();
      if (!response.ok) throw new Error(data.error || 'Nie można odczytać XLSX.');
      const lines = [];
      for (const sheet of data.sheets || []) {
        lines.push('Arkusz: ' + sheet.name);
        for (const row of sheet.rows || []) lines.push(row.map(value => String(value ?? '')).join(' | '));
        lines.push('');
      }
      if (data.errors?.length) lines.push('Uwagi: ' + data.errors.join(' · '));
      lines.push(data.note || 'Podgląd XLSX.');
      status.textContent = lines.join('\n') || 'Brak arkuszy do wyświetlenia.';
    } catch (error) { status.textContent = 'Podgląd nieudany: ' + error.message; }
    event.target.value = '';
  });
  document.getElementById('ag-sync-mrirw')?.addEventListener('click', async () => {
    const button = document.getElementById('ag-sync-mrirw');
    const status = document.getElementById('ag-mrirw-search-results');
    button.disabled = true;
    status.textContent = 'Pobieram trzy pakiety z oficjalnych stron MRiRW: zastosowania, rejestr środków i archiwum etykiet. To może potrwać kilka minut…';
    try {
      const syncPromise = fetch('/api/agrochem/sync-mrirw-use', {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{}'
      }).then(async response => ({ response, data: await response.json() }));
      let outcome = null;
      while (!outcome) {
        outcome = await Promise.race([
          syncPromise,
          new Promise(resolve => window.setTimeout(() => resolve(null), 1000))
        ]);
        if (outcome) break;
        try {
          const progressResponse = await fetch('/api/agrochem/sync-mrirw-use/status', { cache: 'no-store' });
          const progress = await progressResponse.json();
          const received = Number(progress.bytesReceived || 0);
          const total = Number(progress.totalBytes || 0);
          const size = total > 0
            ? ' · ' + Math.round(received / 1024) + ' / ' + Math.round(total / 1024) + ' KB (' +
              Math.round(received * 100 / total) + '%)'
            : (received > 0 ? ' · ' + Math.round(received / 1024) + ' KB' : '');
          status.textContent = (progress.stage || 'Aktualizacja MRiRW…') + size;
          if (progress.error) status.textContent += '\\n' + progress.error;
        } catch { /* the main sync request remains authoritative */ }
      }
      const { response, data } = outcome;
      if (!response.ok || !data.imported) throw new Error(data.error || 'Aktualizacja MRiRW nie powiodła się.');
      const sourceLines = (data.sourceFiles || []).map(file =>
        file.originalFileName + ' · publikacja: ' + (file.publicationDate || file.publicationLabel || 'brak daty w źródle') +
        ' · pobrano: ' + new Date(file.retrievedAt).toLocaleString() +
        ' · SHA-256: ' + file.sha256 +
        (file.hasCompleteMetadata ? '' : ' · NIEPEŁNE METADANE'));
      status.textContent = 'Aktualizacja zakończona: ' + data.count + ' rekordów zastosowań · ' +
        data.registerProductCount + ' nazw środków z rejestru · PDF z tekstem: ' + data.labelTextCount +
        ' / ' + data.labelPdfCount + ' · archiwum PDF: ' + Math.round(data.labelsArchiveBytes / 1024) +
        ' KB · data: ' + data.retrievedOn + '\\n' + data.note +
        '\\nPliki źródłowe i ich pochodzenie:\\n' + sourceLines.join('\\n') +
        (data.registerImportError ? '\\nBłąd odczytu rejestru: ' + data.registerImportError : '') +
        (data.labelIndexError ? '\\nUwagi indeksu PDF: ' + data.labelIndexError : '');
      await refreshAgroProducts();
      await refreshLabelArchiveStatus();
      await searchMrirwUses();
      if (document.getElementById('ag-label-search')?.value.trim()) await searchLabelArchive();
    } catch (error) {
      status.textContent = 'Aktualizacja MRiRW nieudana: ' + error.message;
    } finally { button.disabled = false; }
  });
  document.getElementById('ag-import-mrirw')?.addEventListener('click', () => document.getElementById('ag-mrirw-import-file')?.click());
  document.getElementById('ag-mrirw-import-file')?.addEventListener('change', async event => {
    const file = event.target.files?.[0];
    if (!file) return;
    const status = document.getElementById('ag-mrirw-search-results');
    status.textContent = 'Importuję rekordy MRiRW…';
    try {
      if (file.size > 5 * 1024 * 1024) throw new Error('Plik przekracza limit 5 MB.');
      let response;
      if (file.name.toLowerCase().endsWith('.csv')) {
        response = await fetch('/api/agrochem/import-mrirw-csv', {
          method: 'POST', headers: { 'Content-Type': 'text/csv; charset=utf-8' },
          body: await file.text()
        });
      } else {
        const bytes = new Uint8Array(await file.arrayBuffer());
        let binary = '';
        for (let offset = 0; offset < bytes.length; offset += 0x8000)
          binary += String.fromCharCode(...bytes.subarray(offset, Math.min(offset + 0x8000, bytes.length)));
        response = await fetch('/api/agrochem/import-mrirw-xlsx', {
          method: 'POST', headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ fileName: file.name, base64: btoa(binary) })
        });
      }
      const data = await response.json();
      if (!response.ok || !data.imported) throw new Error((data.errors || [data.error || 'Import odrzucony']).join(' | '));
      status.textContent = 'Zaimportowano ' + data.count + ' rekordów. ' + data.note;
      await searchMrirwUses();
    } catch (error) { status.textContent = 'Import MRiRW nieudany: ' + error.message; }
    event.target.value = '';
  });
  function selectMrirwUse(item, details) {
    const cropText = String(item.crop || '').normalize('NFD').replace(/[\\u0300-\\u036f]/g, '').toLocaleLowerCase('pl');
    const crop = cropText.includes('pszenica') && !cropText.includes('jara') ? 'pszenica ozima'
      : cropText.includes('zyto') && !cropText.includes('jara') ? 'żyto'
      : cropText.includes('rzepak') ? 'rzepak'
      : cropText.includes('kukurydza') ? 'kukurydza' : '';
    if (crop) { document.getElementById('ag-crop').value = crop; document.getElementById('ag-crop').dispatchEvent(new Event('change', { bubbles: true })); }
    document.getElementById('ag-product').value = item.productName || '';
    document.getElementById('ag-target').value = item.target || '';
    document.getElementById('ag-product').dispatchEvent(new Event('input', { bubbles: true }));
    const lines = [
      'DANE REFERENCYJNE MRiRW — NIE SĄ PEŁNĄ ETYKIETĄ',
      'Preparat: ' + (item.productName || 'brak danych'),
      'Numer zezwolenia: ' + (item.authorizationNumber || 'brak danych'),
      'Uprawa: ' + (item.crop || 'brak danych'),
      'Agrofag: ' + (item.target || 'brak danych'),
      'Dawka z rejestru (do sprawdzenia): ' + (item.doseText || 'brak danych'),
      'Termin: ' + (item.timingText || 'brak danych'),
      'Substancja czynna: ' + (item.activeSubstance || 'brak danych'),
      'Ważność zezwolenia: ' + (item.authorizationExpiry || 'brak danych'),
      'Stosowanie do: ' + (item.useEndDate || 'brak danych'),
      'Metoda: ' + (item.applicationMethod || 'brak danych'),
      'Łączne stosowanie: ' + (item.tankMixText || 'brak danych'),
      '',
      'Dawki, BBCH, karencję i ograniczenia potwierdź w aktualnej pełnej etykiecie. Dawka nie została wpisana automatycznie.'
    ];
    details.textContent = lines.join('\\n');
    details.hidden = false;
    const result = document.getElementById('ag-result');
    if (result) result.textContent = 'Wybrano rekord referencyjny MRiRW. Uzupełniono uprawę, preparat i agrofaga; zgodność zabiegu pozostaje NIEPOTWIERDZONA.';
  }
  async function searchMrirwUses() {
    const status = document.getElementById('ag-mrirw-search-results');
    if (!status) return;
    const query = document.getElementById('ag-mrirw-search')?.value || '';
    status.replaceChildren();
    status.textContent = 'Szukam w bazie MRiRW…';
    try {
      const response = await fetch('/api/agrochem/search-mrirw-use', {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ query })
      });
      const data = await response.json();
      if (!response.ok) throw new Error(data.error || 'Błąd wyszukiwania');
      status.replaceChildren();
      const summary = document.createElement('div');
      summary.textContent = 'Baza: ' + data.count + ' rekordów; wyników: ' + data.matches.length + '. Wybierz pozycję, aby uzupełnić uprawę, preparat i agrofaga.';
      status.append(summary);
      const details = document.createElement('pre');
      details.className = 'ag-mrirw-details';
      details.hidden = true;
      status.append(details);
      for (const item of data.matches) {
        const button = document.createElement('button');
        button.type = 'button';
        button.className = 'ag-mrirw-match';
        button.textContent = [item.productName, 'zezw. ' + (item.authorizationNumber || 'brak'), item.crop, item.target,
          item.doseText ? 'dawka: ' + item.doseText : 'brak dawki w eksporcie'].filter(Boolean).join(' · ');
        button.addEventListener('click', () => selectMrirwUse(item, details));
        status.append(button);
      }
      const note = document.createElement('small');
      note.textContent = data.note || 'Dane referencyjne MRiRW nie zastępują aktualnej pełnej etykiety.';
      status.append(note);
      if (!data.matches.length) {
        const empty = document.createElement('div');
        empty.textContent = 'Brak wyników dla podanego zapytania.';
        status.append(empty);
      }
    } catch (error) { status.textContent = 'Wyszukiwanie MRiRW nieudane: ' + error.message; }
  }
  document.getElementById('ag-mrirw-search-button')?.addEventListener('click', searchMrirwUses);
  document.getElementById('ag-mrirw-search')?.addEventListener('keydown', event => {
    if (event.key === 'Enter') searchMrirwUses();
  });
  async function refreshLabelArchiveStatus() {
    const status = document.getElementById('ag-label-archive-status');
    try {
      const response = await fetch('/api/agrochem/labels/status', { cache: 'no-store' });
      if (!response.ok) throw new Error('HTTP ' + response.status);
      const data = await response.json();
      if (status) status.textContent = 'Archiwum PDF: ' + data.pdfCount + ' plików · ' +
        data.searchableCount + ' zindeksowanych. ' + data.note;
    } catch (error) {
      if (status) status.textContent = 'Nie można odczytać archiwum etykiet: ' + error.message;
    }
  }
  async function searchLabelArchive() {
    const query = document.getElementById('ag-label-search')?.value.trim() || '';
    const status = document.getElementById('ag-label-search-results');
    if (!status) return;
    if (query.length < 2) { status.textContent = 'Wpisz co najmniej 2 znaki.'; return; }
    status.textContent = 'Szukam w tekstach etykiet PDF…';
    try {
      const response = await fetch('/api/agrochem/labels/search', {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ query })
      });
      const data = await response.json();
      if (!response.ok) throw new Error(data.error || 'HTTP ' + response.status);
      status.replaceChildren();
      if (!data.matches?.length) {
        const empty = document.createElement('div');
        empty.textContent = 'Nie znaleziono pasujących etykiet PDF.';
        status.append(empty);
      } else {
        for (const match of data.matches) {
          const item = document.createElement('div');
          item.className = 'ag-label-hit';
          const link = document.createElement('a');
          link.href = '/api/agrochem/labels/pdf/' + encodeURIComponent(match.id);
          link.target = '_blank';
          link.rel = 'noopener noreferrer';
          link.textContent = match.fileName + ' · ' + match.pageCount + ' stron';
          const snippet = document.createElement('small');
          snippet.textContent = match.snippet;
          item.append(link, snippet);
          status.append(item);
        }
      }
      const note = document.createElement('small');
      note.textContent = data.note || '';
      status.append(note);
    } catch (error) { status.textContent = 'Wyszukiwanie etykiet nieudane: ' + error.message; }
  }
  document.getElementById('ag-label-search-button')?.addEventListener('click', searchLabelArchive);
  document.getElementById('ag-label-search')?.addEventListener('keydown', event => {
    if (event.key === 'Enter') searchLabelArchive();
  });
  document.getElementById('ag-label-import')?.addEventListener('click', () =>
    document.getElementById('ag-label-archive-file')?.click());
  document.getElementById('ag-label-archive-file')?.addEventListener('change', async event => {
    const file = event.target.files?.[0];
    if (!file) return;
    const status = document.getElementById('ag-label-archive-status');
    status.textContent = 'Importuję PDF-y z archiwum. Odczyt tekstu może potrwać kilka minut…';
    try {
      if (file.size > 150 * 1024 * 1024) throw new Error('Archiwum przekracza limit 150 MB.');
      const response = await fetch('/api/agrochem/labels/import-zip', {
        method: 'POST', headers: { 'Content-Type': 'application/zip' }, body: file
      });
      const data = await response.json();
      if (!response.ok || !data.imported) throw new Error(data.error || 'Import archiwum nie powiódł się.');
      const result = data.result;
      status.textContent = 'Import zakończony: ' + result.textCount + ' PDF z tekstem z ' +
        result.pdfCount + ' plików · pustych: ' + result.emptyCount + ' · błędów: ' +
        result.errorCount + '. ' + data.note +
        (result.errors?.length ? '\\n' + result.errors.slice(0, 5).join(' | ') : '');
      await refreshLabelArchiveStatus();
      if (document.getElementById('ag-label-search')?.value.trim()) await searchLabelArchive();
    } catch (error) { status.textContent = 'Import archiwum etykiet nieudany: ' + error.message; }
    event.target.value = '';
  });
  refreshLabelArchiveStatus();
  fetch('/api/agrochem/mrirw-use/catalog', { cache: 'no-store' }).then(response => response.json())
    .then(data => {
      const status = document.getElementById('ag-mrirw-search-results');
      if (status) status.textContent = 'Baza zastosowań MRiRW: ' + data.count + ' rekordów · ' +
        (data.productCount || 0) + ' nazw środków z rejestru. ' +
        (data.count ? 'Wpisz preparat, uprawę, agrofaga lub substancję i wybierz Szukaj.' : 'Pobierz pakiet MRiRW lub zaimportuj eksport XLSX/CSV.');
    }).catch(() => {});
  async function refreshAgroCatalog() {
    try {
      const response = await fetch('/api/agrochem/catalog', { cache: 'no-store' });
      const data = await response.json();
      document.getElementById('ag-catalog-status').textContent = 'Baza etykiet: ' + data.count + ' rekordów';
    } catch { document.getElementById('ag-catalog-status').textContent = 'Nie można odczytać bazy etykiet.'; }
  }
  document.getElementById('ag-label-file')?.addEventListener('change', async event => {
    const file = event.target.files?.[0];
    if (!file) return;
    const status = document.getElementById('ag-catalog-status');
    status.textContent = 'Importuję i sprawdzam plik CSV…';
    try {
      const response = await fetch('/api/agrochem/import-labels', { method: 'POST', headers: { 'Content-Type': 'text/csv; charset=utf-8' }, body: await file.text() });
      const data = await response.json();
      if (!response.ok || !data.imported) throw new Error((data.errors || []).join(' | ') || 'Import odrzucony');
      status.textContent = 'Zaimportowano ' + data.count + ' zweryfikowanych rekordów.';
      await refreshAgroCatalog();
    } catch (error) { status.textContent = 'Import odrzucony: ' + error.message; }
    event.target.value = '';
  });
  document.getElementById('ag-validate')?.addEventListener('click', async () => {
    const result = document.getElementById('ag-result');
    const number = id => Number(document.getElementById(id).value);
    const bbchText = document.getElementById('ag-bbch').value.trim();
    const request = {
      productName: document.getElementById('ag-product').value.trim(),
      crop: document.getElementById('ag-crop').value,
      target: document.getElementById('ag-target').value.trim(),
      doseUnit: document.getElementById('ag-unit').value,
      dosePerHa: number('ag-dose'),
      applicationDate: document.getElementById('ag-applied-date').value || new Date().toISOString().slice(0, 10),
      bbch: bbchText ? Number(bbchText) : null,
      previousApplications: [],
      applicationHistoryComplete: document.getElementById('ag-history-complete').checked,
      plannedHarvestDate: null
    };
    try {
      const fetchedDates = await refreshAgroHistory(true);
      const manualDates = document.getElementById('ag-previous-dates').value.split(',').map(x => x.trim()).filter(Boolean);
      request.previousApplications = [...new Set([...fetchedDates, ...manualDates])];
    } catch (error) {
      result.textContent = 'Nie udało się pobrać historii zabiegów z działek: ' + error.message;
      return;
    }
    result.textContent = 'Sprawdzam dane etykiety…';
    try {
      const response = await fetch('/api/agrochem/validate', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(request) });
      const data = await response.json();
      if (!response.ok) throw new Error(data.error || 'Błąd kontroli');
      result.textContent = 'Historia działek: ' + request.previousApplications.length + ' wcześniejszych zabiegów znalezionych.\nStatus: ' + data.status + (data.issues?.length ? '\n' + data.issues.map(x => '• ' + x.message).join('\n') : '\nDane wejściowe odpowiadają zaimportowanemu rekordowi. Sprawdź również oryginalną etykietę.') + (data.sourceTitle ? '\nŹródło: ' + data.sourceTitle + ' (' + data.labelVersion + ', pobrano ' + data.sourceRetrievedOn + ')' : '');
    } catch (error) { result.textContent = 'Kontrola nieudana: ' + error.message; }
  });
  refreshAgroCatalog();
  refreshMagnumPorts();
  refresh();
  setInterval(refresh, 1000);
  setInterval(refreshMagnumPorts, 5000);
  setInterval(evaluateMagnumAlarms, 1000);
})();
