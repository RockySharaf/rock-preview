using System.Net;

namespace Anything.Core.Phone;

/// <summary>
/// The page the phone opens: everything it needs is in it, and nothing is loaded from anywhere else. Its script and style
/// run only with the nonce of the answer they came in (<see cref="Policy"/>), and file names reach the page as text, never
/// as HTML. Plain http rules out what browsers keep for secure pages (sharing, keeping the screen on), so it does without.
/// </summary>
internal static class PhonePage
{
    /// <summary>What the page may do, for its Content-Security-Policy header: run its own script and style, and talk to this server.</summary>
    public static string Policy(string nonce)
        => $"default-src 'none'; script-src 'nonce-{nonce}'; style-src 'nonce-{nonce}'; connect-src 'self'; img-src 'self'; "
            + "form-action 'none'; frame-ancestors 'none'; base-uri 'none'";

    /// <summary>The page, with this PC's name at its top.</summary>
    public static string Transfer(string nonce, string computer)
        => Fill(Head + TransferBody, nonce).Replace("%PC%", WebUtility.HtmlEncode(computer), StringComparison.Ordinal);

    /// <summary>What a second phone sees.</summary>
    public static string InUse(string nonce) => Fill(Head + InUseBody, nonce).Replace("%PC%", "RShare", StringComparison.Ordinal);

    static string Fill(string page, string nonce) => page.Replace("%NONCE%", nonce, StringComparison.Ordinal);

    // The referrer line is for Safari, which otherwise leaves out where a file sent to this server comes from (Origin),
    // and the server insists on that.
    const string Head = """
        <!doctype html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <meta name="referrer" content="same-origin">
        <title>%PC%</title>
        <style nonce="%NONCE%">
        :root { color-scheme: light dark; --back: #fff; --text: #1a1a1a; --soft: #5c5c5c; --line: #ddd; --blue: #005fb8; --on-blue: #fff; --bad: #b3261e; }
        @media (prefers-color-scheme: dark) {
          :root { --back: #1c1c1c; --text: #f3f3f3; --soft: #ababab; --line: #3d3d3d; --blue: #60cdff; --on-blue: #000; --bad: #ff99a4; }
        }
        * { box-sizing: border-box; }
        body { margin: 0 auto; max-width: 560px; padding: 20px 16px 40px; background: var(--back); color: var(--text);
          font: 17px/1.4 system-ui, -apple-system, "Segoe UI", Roboto, sans-serif; -webkit-text-size-adjust: 100%; }
        h1 { margin: 0; font-size: 22px; font-weight: 600; overflow-wrap: break-word; }
        h2 { margin: 28px 0 0; font-size: 17px; font-weight: 600; }
        p { margin: 4px 0 0; }
        ul { margin: 0; padding: 0; list-style: none; }
        ul + p { margin-top: 10px; }
        li { padding: 10px 0; border-bottom: 1px solid var(--line); }
        progress { display: block; width: 100%; height: 6px; margin: 8px 0 0; accent-color: var(--blue); }
        .soft { color: var(--soft); font-size: 15px; }
        .bad { color: var(--bad); font-size: 15px; }
        .note { margin-top: 28px; }
        .name { overflow-wrap: break-word; }
        .row { display: flex; align-items: center; justify-content: space-between; gap: 8px; min-height: 44px; }
        .row > :first-child { min-width: 0; }
        .do { display: flex; flex: none; }
        .do a, .do button { display: flex; align-items: center; min-height: 44px; padding: 0 8px; border: 0; background: none;
          color: var(--blue); font: inherit; text-decoration: none; }
        .do > :last-child { padding-right: 0; }
        .pick { position: relative; display: flex; align-items: center; justify-content: center; min-height: 48px; margin: 20px 0 0;
          border-radius: 4px; background: var(--blue); color: var(--on-blue); font-weight: 600; }
        .pick input { position: absolute; inset: 0; width: 100%; height: 100%; opacity: 0; font-size: 17px; }
        .pick:focus-within { outline: 2px solid var(--text); outline-offset: 2px; }
        .off { opacity: .4; }
        [hidden] { display: none; }
        </style>
        </head>

        """;

    const string InUseBody = """
        <body>
        <h1>This code is already in use</h1>
        <p>Press New code on the PC, then scan it with this phone.</p>
        </body>
        </html>
        """;

    const string TransferBody = """
        <body>
        <h1>%PC%</h1>
        <p id="state" class="soft" role="status">Connecting...</p>

        <label id="pick" class="pick">Send files to this PC<input id="input" type="file" multiple></label>
        <ul id="sends"></ul>
        <p id="stay" class="soft" hidden>Keep this page open until they are sent.</p>

        <section id="from">
        <h2>Files from this PC</h2>
        <p id="none" class="soft">None yet. Add them on the PC and they show up here.</p>
        <ul id="files"></ul>
        <p id="photos" class="soft" hidden>To keep a picture or a video with your photos, open it, then hold it or tap Share.</p>
        </section>

        <p class="soft note">Files go straight between this phone and the PC over your own network, not over the internet. They aren't encrypted on the way, so use a network you trust.</p>

        <script nonce="%NONCE%">
        'use strict';
        const get = id => document.getElementById(id);
        const make = (tag, className, text) => {
          const e = document.createElement(tag);
          if (className) e.className = className;
          if (text) e.textContent = text;
          return e;
        };
        const wait = ms => new Promise(done => setTimeout(done, ms));
        const size = n => {
          if (n < 1000) return n + (n === 1 ? ' byte' : ' bytes');
          const units = ['KB', 'MB', 'GB', 'TB'];
          let i = -1;
          do { n /= 1024; i++; } while (n >= 1000 && i < units.length - 1);
          return (n < 10 ? n.toFixed(1) : Math.round(n)) + ' ' + units[i];
        };

        // ---- the PC: is it there, and what does it offer ----

        let room = null, over = false;

        function say(text, bad) {
          const state = get('state');
          if (state.textContent === text) return; // said once, not every few seconds
          state.textContent = text;
          state.className = bad ? 'bad' : 'soft';
        }

        function end(text) {
          over = true;
          say(text, true);
          get('input').disabled = true;
          get('pick').classList.add('off');
          get('from').hidden = true;
        }

        async function watch() {
          let version = '', missed = 0;
          while (!over) {
            try {
              const answer = await fetch('list?v=' + version, { cache: 'no-store' });
              if (answer.status === 404) return end('This code no longer works. Scan the one on the PC now.');
              if (answer.status === 403) return end('This code is already in use. Press New code on the PC, then scan it.');
              if (!answer.ok) throw new Error();
              const list = await answer.json();
              if (list.over === 'code') return end('The PC has a new code. Scan it to go on.');
              if (list.over) return end('RShare was closed on the PC.');
              missed = 0;
              room = list.room;
              say('Connected');
              if (list.version !== version) show(list.files);
              version = list.version;
            } catch (e) {
              // One miss is nothing: the phone was asleep, or changing between access points.
              if (++missed > 1) say('RShare was closed on the PC, or this phone is no longer on its Wi-Fi.', true);
              await wait(2000);
            }
            await wait(50); // the PC holds the answer back while nothing changes
          }
        }

        function show(list) {
          get('files').replaceChildren(...list.map(file => {
            const row = make('li', 'row'), about = make('div'), actions = make('div', 'do');
            about.append(make('div', 'name', file.name), make('div', 'soft',
              file.gone ? 'No longer on the PC' : file.folder ? 'Folder, saved as a .zip' : size(file.size)));
            if (!file.gone) {
              if (file.open) {
                const open = make('a', '', 'Open');
                open.href = 'open/' + file.id;
                open.target = '_blank';
                open.rel = 'noopener';
                actions.append(open);
              }
              const save = make('a', '', 'Save');
              save.href = 'save/' + file.id;
              save.download = file.folder ? file.name + '.zip' : file.name;
              actions.append(save);
            }
            row.append(about, actions);
            return row;
          }));
          get('none').hidden = list.length > 0;
          get('photos').hidden = !list.some(file => file.open && !file.gone);
        }

        // ---- files to the PC, one after another ----

        const sends = [];
        let sending = null;

        get('input').addEventListener('change', event => {
          for (const file of event.target.files) add(file);
          event.target.value = ''; // so that the same file can be chosen again
          next();
        });

        function add(file) {
          const item = { file, waiting: true, box: make('li'), bar: make('progress'), text: make('div', 'soft'), button: make('button') };
          const row = make('div', 'row'), about = make('div'), actions = make('div', 'do');
          item.button.type = 'button';
          item.button.addEventListener('click', () => {
            if (item === sending) item.request.abort();
            else if (item.waiting) stopped(item, 'Not sent');
            else { again(item); next(); }
          });
          about.append(make('div', 'name', file.name), item.text);
          actions.append(item.button);
          row.append(about, actions);
          item.box.append(row, item.bar);
          again(item);
          sends.push(item);
          get('sends').append(item.box);
        }

        function again(item) {
          item.waiting = true;
          item.text.className = 'soft';
          item.text.textContent = 'Waiting, ' + size(item.file.size);
          item.button.textContent = 'Cancel';
          item.bar.hidden = true;
        }

        function stopped(item, why) {
          item.waiting = false;
          item.text.className = 'bad';
          item.text.textContent = why;
          item.button.textContent = 'Retry';
          item.bar.hidden = true;
        }

        function next() {
          if (sending) return;
          const item = sends.find(one => one.waiting);
          get('stay').hidden = !item;
          if (!item) return;
          item.waiting = false;
          if (room !== null && item.file.size > room) {
            stopped(item, "There isn't enough room on the PC for this file.");
            return next();
          }
          send(item);
        }

        function send(item) {
          const request = new XMLHttpRequest(), marks = [];
          const finish = why => {
            sending = null;
            if (why) stopped(item, why);
            next();
          };
          let name = 'file';
          try { name = encodeURIComponent(item.file.name); } catch (e) { } // half a character in it
          sending = item;
          item.request = request;
          item.bar.hidden = false;
          item.bar.value = 0;
          item.text.textContent = '0% of ' + size(item.file.size);
          request.open('POST', 'send');
          request.setRequestHeader('X-File-Name', name);
          request.setRequestHeader('X-File-Modified', String(item.file.lastModified));
          request.upload.addEventListener('progress', event => {
            if (!event.total) return;
            const now = performance.now();
            marks.push([now, event.loaded]);
            while (marks.length > 2 && now - marks[0][0] > 3000) marks.shift(); // the speed of the last three seconds
            const speed = now > marks[0][0] ? (event.loaded - marks[0][1]) * 1000 / (now - marks[0][0]) : 0;
            item.bar.value = event.loaded / event.total;
            item.text.textContent = Math.floor(event.loaded * 100 / event.total) + '% of ' + size(item.file.size)
              + (speed > 0 ? ', ' + size(Math.round(speed)) + '/s' : '');
          });
          request.addEventListener('load', () => {
            if (request.status === 403 || request.status === 404) return finish('Not sent: this code no longer works.');
            if (request.status !== 200) return finish(request.responseText || 'Not sent');
            const saved = JSON.parse(request.responseText).name;
            item.text.textContent = (saved === item.file.name ? 'Sent, ' : 'Sent, saved as ' + saved + ', ') + size(item.file.size);
            item.button.remove();
            item.bar.hidden = true;
            finish();
          });
          request.addEventListener('error', () => finish('Not sent: the connection to the PC was lost.'));
          request.addEventListener('abort', () => finish('Not sent'));
          request.send(item.file);
        }

        watch();
        </script>
        </body>
        </html>
        """;
}
