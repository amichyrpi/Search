using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseYouTubePiPSkip(CoreWebView2 core, CancellationToken token)
    {
        Check(new Uri(core.Source).IsLoopback, "Use only a local imitation of the floating player.");
        foreach (var host in new[] { "www.youtube.com", "youtube.com", "m.youtube.com", "music.youtube.com",
                     "youtube-nocookie.com", "www.youtube-nocookie.com" })
            Check(YouTubePiPSkip.Applies(new Uri("https://" + host)), "Recognize the exact player host " + host);
        foreach (var url in new[] { "https://accounts.youtube.com", "https://www.youtube.com.example.org",
                     "http://www.youtube.com", core.Source })
            Check(!YouTubePiPSkip.Applies(new Uri(url)), "Decline the skip command for " + url);

        Task<string> Run(string script) => core.ExecuteScriptAsync(script).WaitAsync(token);
        Check(await Run("""
            (() => {
              document.body.innerHTML = `
                <div class="html5-video-player ad-showing"><button class="ytp-skip-ad-button">Other</button></div>
                <div id="fixturePlayer" class="html5-video-player ad-showing">
                  <video data-office-float></video>
                  <div><button accesskey="x" class="ytp-ad-skip-button-modern">Skip</button></div>
                </div>`;
              const v = fixturePlayer.querySelector('video'), b = fixturePlayer.querySelector('button');
              document.body.style.visibility = 'hidden';
              window.handled = 0;
              b.addEventListener('click', e => { if (e.isTrusted) handled++; });
            """ + YouTubePiPSkip.Script + """
              window.offer = arm => offerSkip(v, arm);
              window.skipButton = b;
              function denied(set, reset) {
                set();
                const ok = !offer(true) && b.accessKey === 'x';
                reset();
                return ok;
              }
              return offer(false) && b.accessKey === 'x' &&
                denied(() => fixturePlayer.classList.remove('ad-showing'), () => fixturePlayer.classList.add('ad-showing')) &&
                denied(() => b.disabled = true, () => b.disabled = false) &&
                denied(() => b.hidden = true, () => b.hidden = false) &&
                denied(() => b.style.transform = 'scale(0)', () => b.style.transform = '') &&
                denied(() => b.style.pointerEvents = 'none', () => b.style.pointerEvents = '') &&
                denied(() => b.parentElement.style.opacity = '0', () => b.parentElement.style.opacity = '') &&
                denied(() => b.style.visibility = 'hidden', () => b.style.visibility = '') &&
                denied(() => b.parentElement.inert = true, () => b.parentElement.inert = false) &&
                denied(() => v.removeAttribute('data-office-float'), () => v.setAttribute('data-office-float','')) &&
                denied(() => document.body.accessKey = '9', () => document.body.removeAttribute('accesskey')) &&
                denied(() => Object.defineProperty(b,'accessKeyLabel',{value:'Ctrl+9',configurable:true}),
                       () => delete b.accessKeyLabel) && offer(false);
            })()
            """) == "true", "Only the floated player's usable button is offered, without taking an access key.");
        Check(await Run("skipButton.removeAttribute('accesskey'); offer(true)") == "true", "Arm the key for timeout.");
        for (var n = 0; n < 80 && await Run("skipButton.hasAttribute('accesskey')") == "true"; n++)
            await Task.Delay(25, token);
        Check(await Run("!skipButton.hasAttribute('accesskey') && handled===0") == "true",
            "Unused access keys expire without activating the button.");
        Check(await Run("skipButton.accessKey='x'; offer(true) && (skipButton.click(), skipButton.accessKey==='9' && handled===0)") == "true",
            "An untrusted click cannot disarm the access key.");
        await YouTubePiPSkip.Activate(core).WaitAsync(token);
        Check(await Run("handled===1 && skipButton.accessKey==='x'") == "true",
            "Chromium activated the button once and restored its previous key immediately.");
        await Run("document.body.style.visibility=''; document.body.replaceChildren()");
    }
}
