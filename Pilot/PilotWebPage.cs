namespace StraznikPracowni
{
    /// <summary>Strona pilota w telefonie (jeden plik, bez zewnętrznych zasobów – telefon nie musi mieć internetu).</summary>
    internal static class PilotWebPage
    {
        public const string Html = @"<!DOCTYPE html>
<html lang=""pl"">
<head>
<meta charset=""utf-8"">
<meta name=""viewport"" content=""width=device-width, initial-scale=1, maximum-scale=1, user-scalable=no, viewport-fit=cover"">
<meta name=""theme-color"" content=""#141230"">
<title>Pilot – Strażnik Pracowni</title>
<style>
  * { box-sizing: border-box; -webkit-tap-highlight-color: transparent; }
  html, body { margin: 0; height: 100%; }
  body {
    font-family: -apple-system, 'Segoe UI', Roboto, sans-serif; color: #fff;
    background: radial-gradient(circle at 20% 0%, #3a1f8a 0%, transparent 55%), radial-gradient(circle at 100% 100%, #7a1f5c 0%, transparent 50%), #141230;
    display: flex; flex-direction: column; gap: 12px;
    padding: max(14px, env(safe-area-inset-top)) 14px max(14px, env(safe-area-inset-bottom));
    user-select: none; -webkit-user-select: none;
  }
  header { display: flex; align-items: center; gap: 10px; min-width: 0; }
  .dot { width: 10px; height: 10px; border-radius: 50%; background: #6e6a9a; flex: none; }
  .dot.ok { background: #2ee6a6; box-shadow: 0 0 10px #2ee6a6; }
  #window { font-size: 14px; color: #d8d5f5; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .screen {
    position: relative; width: 100%; aspect-ratio: 16 / 9; border-radius: 16px; overflow: hidden;
    background: #0b0a1c; border: 1px solid rgba(255,255,255,.14); flex: none;
  }
  .screen img { width: 100%; height: 100%; object-fit: contain; display: block; }
  .screen.loaded .empty { display: none; }
  .screen .empty { position: absolute; inset: 0; display: flex; align-items: center; justify-content: center; color: #6e6a9a; font-size: 13px; }
  .badge {
    position: absolute; left: 8px; top: 8px; width: 28px; height: 28px; border-radius: 9px; padding: 5px;
    background: rgba(12,40,64,.85); color: #19c3ff; border: 1px solid rgba(25,195,255,.6); display: none;
  }
  .badge svg { width: 100%; height: 100%; display: block; }
  .frozen .badge { display: block; }
  button {
    font: inherit; color: #fff; border: 1px solid rgba(255,255,255,.14); border-radius: 20px;
    background: rgba(255,255,255,.07); display: flex; align-items: center; justify-content: center; gap: 8px;
    touch-action: manipulation; transition: transform .08s, background .08s;
  }
  button:active, button.hit { transform: scale(.97); background: rgba(255,255,255,.16); }
  #freeze { padding: 14px; font-size: 15px; font-weight: 600; flex: none; }
  #freeze svg { width: 20px; height: 20px; }
  #freeze.on { background: rgba(25,195,255,.18); border-color: rgba(25,195,255,.6); color: #8fe1ff; }
  .nav { flex: 1; min-height: 140px; display: grid; grid-template-columns: 1fr 1.4fr; gap: 12px; }
  .nav button { flex-direction: column; font-size: 20px; font-weight: 600; }
  .nav svg { width: 44px; height: 44px; }
  #next { font-size: 24px; font-weight: 700; background: linear-gradient(135deg, #5b3bff, #c13dd8); border: none; }
  #next:active, #next.hit { background: linear-gradient(135deg, #4a2ee0, #a531bd); }
  #msg { text-align: center; font-size: 13px; color: #ffb547; min-height: 0; }
  #msg:empty { display: none; }
</style>
</head>
<body>
  <header><span id=""dot"" class=""dot""></span><div id=""window"">Łączenie z komputerem…</div></header>
  <div id=""screen"" class=""screen"">
    <div class=""empty"">Podgląd ekranu…</div>
    <img id=""shot"" alt="""">
    <span class=""badge"" title=""Uczniowie widzą zamrożony widok""><svg viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round""><path d=""M12 2v20M3.3 7l17.4 10M3.3 17L20.7 7M9 4l3 2 3-2M9 20l3-2 3 2""/></svg></span>
  </div>
  <button id=""freeze"" data-a=""freeze""><svg viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round""><path d=""M12 2v20M3.3 7l17.4 10M3.3 17L20.7 7M9 4l3 2 3-2M9 20l3-2 3 2""/></svg><span id=""freezeText"">Zamroź widok</span></button>
  <div class=""nav"">
    <button id=""prev"" data-a=""prev""><svg viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2.4"" stroke-linecap=""round"" stroke-linejoin=""round""><path d=""M15 5l-7 7 7 7""/></svg>Wstecz</button>
    <button id=""next"" data-a=""next""><svg viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2.4"" stroke-linecap=""round"" stroke-linejoin=""round""><path d=""M9 5l7 7-7 7""/></svg>Dalej</button>
  </div>
  <div id=""msg""></div>
<script>
  var key = new URLSearchParams(location.search).get('k') || '';
  var dot = document.getElementById('dot'), win = document.getElementById('window'), msg = document.getElementById('msg');
  var screen = document.getElementById('screen'), shot = document.getElementById('shot');
  var freeze = document.getElementById('freeze'), freezeText = document.getElementById('freezeText');
  function url(path) { return path + (path.indexOf('?') < 0 ? '?' : '&') + 'k=' + encodeURIComponent(key); }
  function show(d) {
    dot.className = 'dot' + (d ? ' ok' : '');
    if (!d) { msg.textContent = 'Brak połączenia z komputerem – sprawdź Wi-Fi telefonu.'; return; }
    msg.textContent = '';
    win.textContent = d.window || 'Połączono z komputerem';
    screen.classList.toggle('frozen', !!d.frozen);
    freeze.classList.toggle('on', !!d.frozen);
    freezeText.textContent = d.frozen ? 'Odmroź widok' : 'Zamroź widok';
  }
  function call(path, method) {
    return fetch(url(path), { method: method || 'GET', cache: 'no-store' })
      .then(function (r) { if (!r.ok) throw r; return r.json(); })
      .then(show).catch(function () { show(null); });
  }
  document.querySelectorAll('button[data-a]').forEach(function (b) {
    b.addEventListener('click', function () {
      if (navigator.vibrate) navigator.vibrate(25);
      b.classList.add('hit'); setTimeout(function () { b.classList.remove('hit'); }, 120);
      call('/api/key?a=' + b.getAttribute('data-a'), 'POST').then(function () { setTimeout(refresh, 150); });
    });
  });
  // Podgląd: następny obraz dopiero po wczytaniu poprzedniego (bez zapychania Wi-Fi).
  var loading = false;
  function refresh() {
    if (loading || document.hidden) return;
    loading = true;
    var img = new Image();
    img.onload = function () { shot.src = img.src; screen.classList.add('loaded'); loading = false; };
    img.onerror = function () { loading = false; };
    img.src = url('/api/screen?t=' + Date.now());
  }
  setInterval(refresh, 500);
  call('/api/state');
  setInterval(function () { if (!document.hidden) call('/api/state'); }, 2000);
  refresh();
</script>
</body>
</html>";
    }
}
