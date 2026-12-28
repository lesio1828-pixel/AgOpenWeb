// Magnum Monitor — read-only live view of the local USB adapter.
(() => {
  const panel = document.getElementById('magnum-panel');
  const open = document.getElementById('ln-modules');
  const close = document.getElementById('mag-close');
  const modules = document.getElementById('modules-panel');
  const modulesClose = document.getElementById('modules-close');
  const message = document.getElementById('module-message');
  if (!panel || !open || !close) return;
  open.addEventListener('pointerdown', e => { e.stopPropagation(); modules.hidden = !modules.hidden; panel.hidden = true; });
  modulesClose?.addEventListener('pointerdown', e => { e.stopPropagation(); modules.hidden = true; });
  document.getElementById('module-magnum')?.addEventListener('pointerdown', e => { e.stopPropagation(); modules.hidden = true; panel.hidden = false; });
  document.getElementById('module-agrochem')?.addEventListener('pointerdown', e => { e.stopPropagation(); message.textContent = 'AgroChem GPS: trwa przenoszenie logiki etykiet, ewidencji i pomiaru GPS z WinForms.'; });
  document.getElementById('module-geoportal')?.addEventListener('pointerdown', e => { e.stopPropagation(); message.textContent = 'Geoportal: następny etap obejmie wyszukiwanie działek, pobieranie granic i wybór działek na mapie.'; });
  close.addEventListener('pointerdown', e => { e.stopPropagation(); panel.hidden = true; });
  const put = (id, value, digits = 0) => {
    const el = document.getElementById(id);
    el.textContent = value == null ? '—' : (typeof value === 'number' ? value.toFixed(digits) : value);
  };
  function draw(history) {
    const canvas = document.getElementById('mag-chart'), ctx = canvas.getContext('2d');
    ctx.clearRect(0, 0, canvas.width, canvas.height);
    const vals = (history || []).map(x => x.engineRpm).filter(x => Number.isFinite(x));
    if (vals.length < 2) { ctx.fillStyle = '#aab4bf'; ctx.font = '14px system-ui'; ctx.fillText('Brak próbek do wykresu', 12, 28); return; }
    const min = Math.min(0, ...vals), max = Math.max(1000, ...vals), pad = 12;
    ctx.strokeStyle = '#667482'; ctx.lineWidth = 1; ctx.beginPath(); ctx.moveTo(pad, pad); ctx.lineTo(pad, canvas.height-pad); ctx.lineTo(canvas.width-pad, canvas.height-pad); ctx.stroke();
    ctx.strokeStyle = '#62c6a5'; ctx.lineWidth = 2; ctx.beginPath();
    vals.forEach((v, i) => { const x = pad + i * (canvas.width - 2*pad) / (vals.length-1); const y = canvas.height-pad-(v-min)/(max-min)*(canvas.height-2*pad); if (i===0) ctx.moveTo(x,y); else ctx.lineTo(x,y); });
    ctx.stroke();
  }
  async function refresh() {
    try {
      const response = await fetch('/api/magnum', { cache: 'no-store' });
      if (!response.ok) throw new Error('HTTP ' + response.status);
      const data = await response.json(), t = data.latest;
      const link = document.getElementById('mag-link');
      link.textContent = data.connected ? 'Adapter USB połączony' : (t ? 'Brak świeżych danych z adaptera' : 'Oczekiwanie na dane z adaptera USB');
      link.className = 'mag-link ' + (data.connected ? 'online' : 'offline');
      put('mag-rpm', t?.engineRpm);
      put('mag-engine', t?.engineTemperatureC, 1);
      put('mag-voltage', t?.batteryVoltage, 1);
      put('mag-fuel', t?.fuelLevelPercent, 0);
      put('mag-oil', t?.oilPressureSwitchOn == null ? null : (t.oilPressureSwitchOn ? 'WŁ.' : 'WYŁ.'));
      put('mag-oil-state', t?.oilPressureSwitchOn == null ? 'brak sygnału' : 'stan przełącznika');
      put('mag-trans', t?.transmissionTemperatureC, 1);
      document.getElementById('mag-updated').textContent = t?.receivedAtUtc ? 'Ostatni odczyt: ' + new Date(t.receivedAtUtc).toLocaleTimeString() : 'Oczekiwanie na pierwszy odczyt…';
      draw(data.history);
    } catch (error) {
      const link = document.getElementById('mag-link');
      link.textContent = 'Nie można pobrać danych: ' + error.message;
      link.className = 'mag-link offline';
    }
  }
  refresh();
  setInterval(refresh, 1000);
})();
