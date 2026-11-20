namespace RorexAutoResume.App;

/// <summary>
/// Versioned, self-contained DOM adapter. Keeping all selectors here makes
/// ChatGPT markup changes diagnosable without mixing them into worker logic.
/// </summary>
internal static class ChatGptDomAdapter
{
    // v15: the finished-turn action bar no longer exposes "Regenerate response",
    // "Rate response", or copy-turn-action-button. Completion is the assistant
    // row (Copy, Read aloud, Feedback, Share, More actions), which is a sibling
    // of the assistant unit and lives under [data-turn-key]. The user row uses
    // different labels ("Copy message", "Share prompt") and must not match.
    public const string Version = "chatgpt-dom-v15";

    public const string StatusObserverScript =
        """
        (() => {
          if (window !== window.top) return;
          if (window.__rorexStatusObserverInstalled) return;
          window.__rorexStatusObserverInstalled = true;
          let timer = 0;
          let last = {};
          let lastSentAt = 0;
          const visible = element => {
            if (!element) return false;
            const style = getComputedStyle(element);
            return style.visibility !== 'hidden' && style.display !== 'none' &&
              !!(element.offsetWidth || element.offsetHeight || element.getClientRects().length);
          };
          const turnSelector =
            'article[data-testid^="conversation-turn-"], section[data-turn], [data-turn-id-container], ' +
            '[data-chatgpt-search-unit-key$=":assistant"], [data-chatgpt-search-unit-key$=":user"], ' +
            '[data-content-search-unit-key$=":assistant"], [data-content-search-unit-key$=":user"]';
          const roleOf = turn => {
            const unitKey = (
              turn.getAttribute?.('data-chatgpt-search-unit-key') ||
              turn.getAttribute?.('data-content-search-unit-key') ||
              '').toLowerCase();
            if (unitKey.endsWith(':assistant')) return 'assistant';
            if (unitKey.endsWith(':user')) return 'user';
            const explicit = (
              turn.getAttribute?.('data-turn') ||
              turn.getAttribute?.('data-message-author-role') ||
              turn.getAttribute?.('data-conversation-role') ||
              turn.querySelector?.('[data-message-author-role]')?.getAttribute('data-message-author-role') ||
              '').toLowerCase();
            if (explicit === 'assistant' || explicit === 'user') return explicit;
            if (turn.matches?.('[data-user-message-bubble="true"]')) return 'user';
            const nestedAssistantUnit = turn.querySelector?.(
              '[data-chatgpt-search-unit-key$=":assistant"], [data-content-search-unit-key$=":assistant"]');
            const nestedUserUnit = turn.querySelector?.(
              '[data-chatgpt-search-unit-key$=":user"], [data-content-search-unit-key$=":user"]');
            if (nestedAssistantUnit && nestedUserUnit) return '';
            if (nestedAssistantUnit) return 'assistant';
            if (nestedUserUnit) return 'user';
            const conversationRoleElement = turn.querySelector?.('[data-conversation-role]');
            const conversationRole = (
              conversationRoleElement?.getAttribute('data-conversation-role') || '').toLowerCase();
            if (conversationRole === 'assistant' || conversationRole === 'user') {
              return conversationRole;
            }
            const heading = [...(turn.querySelectorAll?.('h1,h2,h3,h4,h5,h6') || [])]
              .map(element => (element.innerText || element.textContent || '').replace(/\s+/g, ' ').trim())
              .find(Boolean) || '';
            if (/^(chatgpt|assistant)\s+said:?$/i.test(heading)) return 'assistant';
            if (/^(you|user)\s+said:?$/i.test(heading)) return 'user';
            if (turn.querySelector?.(
                '[aria-label="Response actions"], [data-testid="copy-turn-action-button"], ' +
                '.turn-action-controls, button[aria-label="Regenerate response"]')) {
              return 'assistant';
            }
            return '';
          };
          const messagesFor = role => {
            const nodes = [];
            document.querySelectorAll(`[data-message-author-role="${role}"]`).forEach(node =>
              nodes.push(node.closest(turnSelector) || node));
            document.querySelectorAll(turnSelector).forEach(turn => {
              if (roleOf(turn) === role) {
                nodes.push(
                  turn.closest(`[data-chatgpt-search-unit-key$=":${role}"]`) || turn);
              }
            });
            return [...new Set(nodes)].sort((left, right) =>
              left === right ? 0 :
              left.compareDocumentPosition(right) & Node.DOCUMENT_POSITION_FOLLOWING ? -1 : 1);
          };
          const read = () => {
            const stopControl = !!document.querySelector(
              '[data-testid="stop-button"], button[aria-label="Stop"], button[aria-label*="Stop generating"], button[aria-label*="Stop streaming"], button[aria-label*="Stop response"]');
            const assistant = messagesFor('assistant');
            const turns = [...document.querySelectorAll(turnSelector)];
            const lastTurn = turns.at(-1);
            if (stopControl && lastTurn && roleOf(lastTurn) !== 'user' && !assistant.includes(lastTurn)) {
              assistant.push(lastTurn);
            }
            const current = assistant.at(-1);
            const textNode = current?.querySelector(
              '[data-markdown-text-style="assistant-message"], ' +
              '[data-testid="conversation-turn-content"], .markdown, [class*="markdown"]') || current;
            // innerText is layout-sensitive and can inject newlines between
            // linkified spans, corrupting otherwise valid JSON string values.
            const text = (textNode?.textContent || '').trim();
            let hash = 2166136261;
            for (let index = 0; index < text.length; index++) {
              hash ^= text.charCodeAt(index);
              hash = Math.imul(hash, 16777619);
            }
            const messageNode =
              current?.querySelector?.('[data-message-author-role="assistant"]') || current;
            const messageId =
              messageNode?.getAttribute?.('data-message-id') ||
              messageNode?.getAttribute?.('data-chatgpt-search-message-ids') ||
              messageNode?.id || '';
            const turn = current?.matches?.(turnSelector) ? current : current?.closest(turnSelector);
            const actionScope = current?.closest?.('[data-turn-key]') || turn;
            const turnState = (actionScope?.querySelector('[data-talvt-turn-state]')
              ?.getAttribute('data-talvt-turn-state') || '').toLowerCase();
            const streaming = stopControl || !!current?.querySelector('.streaming-animation') ||
              (turnState !== '' && turnState !== 'complete');
            const complete = !streaming && !!actionScope?.querySelector(
              '[aria-label="Response actions"], [data-testid="copy-turn-action-button"], ' +
              'button[aria-label="Regenerate response"], button[aria-label="Rate response"], ' +
              '.turn-action-controls button[aria-label="Copy"], ' +
              '.turn-action-controls button[aria-label="Read aloud"], ' +
              '.turn-action-controls button[aria-label="Feedback"], ' +
              '.turn-action-controls button[aria-label="More actions"], ' +
              '.turn-action-controls button[aria-label="Share"]');
            const throttlePattern =
              /you.ve reached (the|your) limit|too many requests|requests too quickly|temporarily (limited|restricted)|rate limit|try again later|please wait (a )?few minutes|unusual activity/;
            const notices = [...document.querySelectorAll(
              '[role="dialog"], [role="alert"], [role="status"], [aria-live="assertive"], [data-testid*="toast"], [class*="toast"], [data-testid*="error"]')];
            const throttleNotice = notices.find(element =>
              visible(element) && throttlePattern.test((element.innerText || '').toLowerCase()));
            const composer = [...document.querySelectorAll(
              '#prompt-textarea, textarea[data-testid="prompt-textarea"], textarea[data-id="root"], form textarea, form [contenteditable="true"]')]
              .find(visible);
            const composerText = composer
              ? (('value' in composer ? composer.value : (composer.innerText || composer.textContent || '')) || '')
              : '';
            const path = location.pathname;
            return {
              source: 'rorex-chatgpt-status-v1',
              count: assistant.length,
              userCount: messagesFor('user').length,
              len: text.length,
              streaming,
              complete,
              codeBlocks: current?.querySelectorAll('pre').length || 0,
              sig: current ? `${messageId}|${text.length}|${(hash >>> 0).toString(16)}` : '',
              path,
              composerChars: composerText.trim().length,
              blocked: !!throttleNotice,
              blockReason: (throttleNotice?.innerText || '').trim().slice(0, 300),
              login: path.toLowerCase().includes('/auth/') || path.toLowerCase().includes('/login')
            };
          };
          const send = (force = false) => {
            try {
              const now = Date.now();
              const state = read();
              const changed = state.count !== last.count ||
                state.userCount !== last.userCount ||
                state.streaming !== last.streaming ||
                state.complete !== last.complete ||
                state.codeBlocks !== last.codeBlocks ||
                state.blocked !== last.blocked ||
                state.login !== last.login ||
                state.composerChars !== last.composerChars;
              const contentMoved = Math.abs(state.len - (last.len ?? -1)) >= 250 ||
                (!state.streaming && state.sig !== last.sig);
              const heartbeatDue = state.streaming && now - lastSentAt >= 1500;
              if (!force && !changed && !contentMoved && !heartbeatDue) return;
              last = state;
              lastSentAt = now;
              window.chrome?.webview?.postMessage(JSON.stringify(state));
            } catch {}
          };
          const schedule = () => {
            clearTimeout(timer);
            timer = setTimeout(() => send(false), 200);
          };
          const start = () => {
            try {
              new MutationObserver(schedule).observe(
                document.documentElement || document,
                { subtree:true, childList:true, characterData:true, attributes:true,
                  attributeFilter:['disabled','aria-disabled','data-testid'] });
            } catch {}
            document.addEventListener('visibilitychange', () => send(true));
            window.addEventListener('load', () => send(true));
            setInterval(() => send(false), 1500);
            send(true);
          };
          if (document.documentElement) start();
          else document.addEventListener('DOMContentLoaded', start, { once:true });
        })();
        """;

    public const string PageStateScript =
        """
        (() => {
          const url = location.href.toLowerCase();
          const visible = element => {
            if (!element) return false;
            const style = getComputedStyle(element);
            return style.visibility !== 'hidden' && style.display !== 'none' &&
              !!(element.offsetWidth || element.offsetHeight || element.getClientRects().length);
          };
          const throttlePattern =
            /you.ve reached (the|your) limit|too many requests|requests too quickly|temporarily (limited|restricted)|rate limit|try again later|please wait (a )?few minutes|unusual activity/;
          const notices = [...document.querySelectorAll(
            '[role="dialog"], [role="alert"], [role="status"], [aria-live="assertive"], [data-testid*="toast"], [class*="toast"], [data-testid*="error"]')];
          const throttleNotice = notices.find(element =>
            visible(element) && throttlePattern.test((element.innerText || '').toLowerCase()));
          const composer = [...document.querySelectorAll(
            '#prompt-textarea, textarea[data-testid="prompt-textarea"], textarea[data-id="root"], textarea[placeholder*="Message"], form [contenteditable="true"]')]
            .find(visible);
          const login = url.includes('/auth/') || url.includes('/login') ||
            (!composer && [...document.querySelectorAll('button,a')].some(
              x => /^(log in|sign up)$/i.test((x.textContent || '').trim())));
          return JSON.stringify({
            login,
            composer: !!composer,
            blocked: !!throttleNotice,
            blockReason: (throttleNotice?.innerText || '').trim().slice(0, 300),
            url: location.href,
            title: document.title
          });
        })()
        """;

    public const string DismissThrottleNoticeScript =
        """
        (() => {
          const visible = element => {
            if (!element) return false;
            const style = getComputedStyle(element);
            return style.visibility !== 'hidden' && style.display !== 'none' &&
              !!(element.offsetWidth || element.offsetHeight || element.getClientRects().length);
          };
          const throttlePattern =
            /you.ve reached (the|your) limit|too many requests|requests too quickly|temporarily (limited|restricted)|rate limit|try again later|please wait (a )?few minutes|unusual activity/;
          const notices = [...document.querySelectorAll(
            '[role="dialog"], [role="alert"], [role="status"], [aria-live="assertive"], [data-testid*="toast"], [class*="toast"], [data-testid*="error"]')];
          const notice = notices.find(element =>
            visible(element) && throttlePattern.test((element.innerText || '').toLowerCase()));
          if (!notice) return JSON.stringify({ ok:true, dismissed:false });
          const button = [...notice.querySelectorAll('button')].find(element => {
            const labels = [
              element.innerText,
              element.textContent,
              element.getAttribute('aria-label'),
              element.getAttribute('title')
            ].filter(Boolean);
            return visible(element) && labels.some(value =>
              /^(got it|ok|okay|dismiss|close)$/i.test(value.replace(/\s+/g, ' ').trim()));
          });
          if (!button) {
            return JSON.stringify({
              ok:true, dismissed:false, reason:'dismiss_control_not_found'
            });
          }
          button.click();
          return JSON.stringify({ ok:true, dismissed:true });
        })()
        """;

    public const string PreparePromptInsertionScript =
        """
        (() => {
          const visible = element => {
            if (!element) return false;
            const style = getComputedStyle(element);
            return style.visibility !== 'hidden' && style.display !== 'none' &&
              !!(element.offsetWidth || element.offsetHeight || element.getClientRects().length);
          };
          const candidates = [...document.querySelectorAll(
            '#prompt-textarea, textarea[data-testid="prompt-textarea"], textarea[data-id="root"], form textarea, form [contenteditable="true"]')]
            .filter(visible);
          const editor = candidates.find(element => element.id === 'prompt-textarea') || candidates[0];
          if (!editor) return JSON.stringify({ ok:false, reason:'composer_not_found' });
          const previous = (('value' in editor
            ? editor.value
            : (editor.innerText || editor.textContent || '')) || '');
          editor.scrollIntoView({ block:'center', inline:'nearest' });
          editor.focus();
          if (editor instanceof HTMLTextAreaElement || editor instanceof HTMLInputElement) {
            editor.setSelectionRange(0, editor.value.length);
          } else {
            const selection = window.getSelection();
            const range = document.createRange();
            range.selectNodeContents(editor);
            selection.removeAllRanges();
            selection.addRange(range);
          }
          return JSON.stringify({
            ok:true,
            staleChars:previous.trim().length
          });
        })()
        """;

    public static string VerifyPromptScript(string promptJson) =>
        $$"""
        (() => {
          const expected = {{promptJson}};
          const normalize = value => (value || '')
            .normalize('NFC')
            .replace(/[\u200B\uFEFF]/g, '')
            // ChatGPT's rich-text editor can insert layout whitespace around
            // auto-linkified URLs. Whitespace is immaterial in a pasted job
            // description, so verify every non-whitespace code point instead.
            .replace(/\s+/gu, '');
          const visible = element => {
            if (!element) return false;
            const style = getComputedStyle(element);
            return style.visibility !== 'hidden' && style.display !== 'none' &&
              !!(element.offsetWidth || element.offsetHeight || element.getClientRects().length);
          };
          const candidates = [...document.querySelectorAll(
            '#prompt-textarea, textarea[data-testid="prompt-textarea"], textarea[data-id="root"], form textarea, form [contenteditable="true"]')]
            .filter(visible);
          const editor = candidates.find(element => element.id === 'prompt-textarea') || candidates[0];
          if (!editor) return JSON.stringify({ ok:false, reason:'composer_not_found' });
          const normalizedExpected = normalize(expected);
          const hasValue = 'value' in editor;
          const normalizedInnerText = normalize(
            hasValue ? editor.value : (editor.innerText || ''));
          const normalizedTextContent = normalize(
            hasValue ? editor.value : (editor.textContent || ''));
          const innerTextMatches =
            normalizedExpected.length > 0 && normalizedInnerText === normalizedExpected;
          const textContentMatches =
            normalizedExpected.length > 0 && normalizedTextContent === normalizedExpected;
          const ok = innerTextMatches || textContentMatches;
          const normalizedActual = innerTextMatches
            ? normalizedInnerText
            : textContentMatches
              ? normalizedTextContent
              : normalizedInnerText;
          const expectedPoints = Array.from(normalizedExpected);
          const actualPoints = Array.from(normalizedActual);
          let mismatchIndex = 0;
          while (mismatchIndex < expectedPoints.length &&
                 mismatchIndex < actualPoints.length &&
                 expectedPoints[mismatchIndex] === actualPoints[mismatchIndex]) {
            mismatchIndex++;
          }
          let matchingSuffix = 0;
          while (matchingSuffix < expectedPoints.length - mismatchIndex &&
                 matchingSuffix < actualPoints.length - mismatchIndex &&
                 expectedPoints.at(-1 - matchingSuffix) === actualPoints.at(-1 - matchingSuffix)) {
            matchingSuffix++;
          }
          const expectedDifferenceLength =
            expectedPoints.length - mismatchIndex - matchingSuffix;
          const actualDifferenceLength =
            actualPoints.length - mismatchIndex - matchingSuffix;
          const safeCodePoint = value => {
            if (!value) return '';
            const number = value.codePointAt(0);
            const isInvisible =
              number <= 0x20 ||
              number === 0x7f ||
              number === 0xad ||
              number === 0x200b ||
              number === 0x200c ||
              number === 0x200d ||
              number === 0x2060 ||
              number === 0xfeff;
            return isInvisible
              ? `U+${number.toString(16).toUpperCase().padStart(4, '0')}`
              : 'REDACTED';
          };
          return JSON.stringify({
            ok,
            reason:ok ? '' : 'composer_text_mismatch',
            expectedChars:normalizedExpected.length,
            actualChars:normalizedActual.length,
            innerTextChars:normalizedInnerText.length,
            textContentChars:normalizedTextContent.length,
            matchedSource:innerTextMatches
              ? (hasValue ? 'value' : 'innerText')
              : textContentMatches
                ? 'textContent'
                : '',
            mismatchIndex,
            expectedDifferenceLength,
            actualDifferenceLength,
            expectedCodePoint:safeCodePoint(expectedPoints[mismatchIndex]),
            actualCodePoint:safeCodePoint(actualPoints[mismatchIndex])
          });
        })()
        """;

    public const string ComposerActionStateScript =
        """
        (() => {
          const visible = element => {
            if (!element) return false;
            const style = getComputedStyle(element);
            return style.visibility !== 'hidden' && style.display !== 'none' &&
              !!(element.offsetWidth || element.offsetHeight || element.getClientRects().length);
          };
          const candidates = [...document.querySelectorAll(
            '#prompt-textarea, textarea[data-testid="prompt-textarea"], textarea[data-id="root"], form textarea, form [contenteditable="true"]')]
            .filter(visible);
          const composer = candidates.find(element => element.id === 'prompt-textarea') || candidates[0];
          if (!composer) return JSON.stringify({ ok:false, reason:'composer_not_found' });
          const root = composer.closest('form') || composer.parentElement || document;
          const buttons = [...root.querySelectorAll([
            'button[data-testid="send-button"]',
            'button[data-testid="composer-send-button"]',
            'button[aria-label*="Send prompt" i]',
            'button[aria-label="Send message" i]',
            'button[aria-label="Send" i]'
          ].join(','))].filter(visible);
          const button = buttons.find(candidate => {
            const semantic = [
              candidate.getAttribute('aria-label'),
              candidate.getAttribute('data-testid'),
              candidate.getAttribute('title'),
              candidate.innerText
            ].filter(Boolean).join(' ').toLowerCase();
            return /send|submit/.test(semantic) &&
              !/voice|dictat|microphone|audio/.test(semantic);
          });
          const text = (('value' in composer
            ? composer.value
            : (composer.innerText || composer.textContent || '')) || '');
          if (!button) {
            return JSON.stringify({
              ok:true, enabled:false, isSend:false, isVoice:false,
              composerChars:text.trim().length, signature:'none'
            });
          }
          const semantic = [
            button.getAttribute('aria-label'),
            button.getAttribute('data-testid'),
            button.getAttribute('title'),
            button.innerText
          ].filter(Boolean).join('|');
          return JSON.stringify({
            ok:true,
            enabled:!button.disabled && button.getAttribute('aria-disabled') !== 'true',
            isSend:/send|submit/i.test(semantic),
            isVoice:/voice|dictat|microphone|audio/i.test(semantic),
            composerChars:text.trim().length,
            signature:`${semantic}|${button.disabled}|${button.getAttribute('aria-disabled') || ''}`
          });
        })()
        """;

    public const string SendPromptScript =
        """
        (() => {
          const visible = element => {
            if (!element) return false;
            const style = getComputedStyle(element);
            return style.visibility !== 'hidden' && style.display !== 'none' &&
              style.pointerEvents !== 'none' &&
              !!(element.offsetWidth || element.offsetHeight || element.getClientRects().length);
          };
          const composers = [...document.querySelectorAll(
            '#prompt-textarea, textarea[data-testid="prompt-textarea"], textarea[data-id="root"], form textarea, form [contenteditable="true"]')]
            .filter(visible);
          const composer = composers.find(element => element.id === 'prompt-textarea') || composers[0];
          if (!composer) {
            return JSON.stringify({ ok:false, reason:'composer_not_found' });
          }
          const root = composer.closest('form') || composer.parentElement;
          if (!root) {
            return JSON.stringify({ ok:false, reason:'composer_root_not_found' });
          }
          const buttons = [...root.querySelectorAll('button')];
          const button = buttons.find(candidate => {
            const semantic = [
              candidate.getAttribute('aria-label'),
              candidate.getAttribute('data-testid'),
              candidate.getAttribute('title'),
              candidate.innerText
            ].filter(Boolean).join(' ').toLowerCase();
            return !candidate.disabled &&
              candidate.getAttribute('aria-disabled') !== 'true' &&
              visible(candidate) &&
              /send|submit/.test(semantic) &&
              !/voice|dictat|microphone|audio/.test(semantic);
          });
          if (button) {
            button.scrollIntoView({ block:'nearest', inline:'nearest' });
            button.focus();
            button.click();
            return JSON.stringify({
              ok:true,
              method:'composer_send_button',
              label:button.getAttribute('aria-label') || '',
              testId:button.getAttribute('data-testid') || ''
            });
          }
          return JSON.stringify({ ok:false, reason:'composer_send_button_not_found' });
        })()
        """;

    public const string StopGeneratingScript =
        """
        (() => {
          const visible = element => {
            if (!element) return false;
            const style = getComputedStyle(element);
            return style.visibility !== 'hidden' && style.display !== 'none' &&
              !!(element.offsetWidth || element.offsetHeight || element.getClientRects().length);
          };
          const selector = [
            '[data-testid="stop-button"]',
            'button[aria-label="Stop" i]',
            'button[aria-label*="Stop generating" i]',
            'button[aria-label*="Stop streaming" i]',
            'button[aria-label*="Stop response" i]',
            'button[title*="Stop generating" i]'
          ].join(',');
          const button = [...document.querySelectorAll(selector)]
            .find(candidate =>
              visible(candidate) &&
              !candidate.disabled &&
              candidate.getAttribute('aria-disabled') !== 'true');
          if (!button) {
            return JSON.stringify({ ok:true, stopped:false, reason:'stop_button_not_found' });
          }
          button.click();
          return JSON.stringify({ ok:true, stopped:true });
        })()
        """;

    public const string ResponseStateScript =
        """
        (() => {
          const turnSelector =
            'article[data-testid^="conversation-turn-"], section[data-turn], [data-turn-id-container], ' +
            '[data-chatgpt-search-unit-key$=":assistant"], [data-chatgpt-search-unit-key$=":user"], ' +
            '[data-content-search-unit-key$=":assistant"], [data-content-search-unit-key$=":user"]';
          const roleOf = turn => {
            const unitKey = (
              turn.getAttribute?.('data-chatgpt-search-unit-key') ||
              turn.getAttribute?.('data-content-search-unit-key') ||
              '').toLowerCase();
            if (unitKey.endsWith(':assistant')) return 'assistant';
            if (unitKey.endsWith(':user')) return 'user';
            const explicit = (
              turn.getAttribute?.('data-turn') ||
              turn.getAttribute?.('data-message-author-role') ||
              turn.getAttribute?.('data-conversation-role') ||
              turn.querySelector?.('[data-message-author-role]')?.getAttribute('data-message-author-role') ||
              '').toLowerCase();
            if (explicit === 'assistant' || explicit === 'user') return explicit;
            if (turn.matches?.('[data-user-message-bubble="true"]')) return 'user';
            const nestedAssistantUnit = turn.querySelector?.(
              '[data-chatgpt-search-unit-key$=":assistant"], [data-content-search-unit-key$=":assistant"]');
            const nestedUserUnit = turn.querySelector?.(
              '[data-chatgpt-search-unit-key$=":user"], [data-content-search-unit-key$=":user"]');
            if (nestedAssistantUnit && nestedUserUnit) return '';
            if (nestedAssistantUnit) return 'assistant';
            if (nestedUserUnit) return 'user';
            const conversationRoleElement = turn.querySelector?.('[data-conversation-role]');
            const conversationRole = (
              conversationRoleElement?.getAttribute('data-conversation-role') || '').toLowerCase();
            if (conversationRole === 'assistant' || conversationRole === 'user') {
              return conversationRole;
            }
            const heading = [...(turn.querySelectorAll?.('h1,h2,h3,h4,h5,h6') || [])]
              .map(element => (element.innerText || element.textContent || '').replace(/\s+/g, ' ').trim())
              .find(Boolean) || '';
            if (/^(chatgpt|assistant)\s+said:?$/i.test(heading)) return 'assistant';
            if (/^(you|user)\s+said:?$/i.test(heading)) return 'user';
            if (turn.querySelector?.(
                '[aria-label="Response actions"], [data-testid="copy-turn-action-button"], ' +
                '.turn-action-controls, button[aria-label="Regenerate response"]')) {
              return 'assistant';
            }
            return '';
          };
          const messagesFor = role => {
            const nodes = [];
            document.querySelectorAll(`[data-message-author-role="${role}"]`).forEach(node =>
              nodes.push(node.closest(turnSelector) || node));
            document.querySelectorAll(turnSelector).forEach(turn => {
              if (roleOf(turn) === role) {
                nodes.push(
                  turn.closest(`[data-chatgpt-search-unit-key$=":${role}"]`) || turn);
              }
            });
            return [...new Set(nodes)].sort((left, right) =>
              left === right ? 0 :
              left.compareDocumentPosition(right) & Node.DOCUMENT_POSITION_FOLLOWING ? -1 : 1);
          };
          const stopControl = !!document.querySelector(
            '[data-testid="stop-button"], button[aria-label="Stop"], button[aria-label*="Stop generating"], button[aria-label*="Stop streaming"], button[aria-label*="Stop response"]');
          const assistant = messagesFor('assistant');
          const turns = [...document.querySelectorAll(turnSelector)];
          const lastTurn = turns.at(-1);
          if (stopControl && lastTurn && roleOf(lastTurn) !== 'user' && !assistant.includes(lastTurn)) {
            assistant.push(lastTurn);
          }
          const last = assistant.at(-1);
          const textNode = last?.querySelector(
            '[data-markdown-text-style="assistant-message"], ' +
            '[data-testid="conversation-turn-content"], .markdown, [class*="markdown"]') || last;
          // Preserve the serialized JSON across links and styled inline spans.
          const text = (textNode?.textContent || '').trim();
          let hash = 2166136261;
          for (let index = 0; index < text.length; index++) {
            hash ^= text.charCodeAt(index);
            hash = Math.imul(hash, 16777619);
          }
          const messageNode = last?.querySelector?.('[data-message-author-role="assistant"]') || last;
          const messageId =
            messageNode?.getAttribute?.('data-message-id') ||
            messageNode?.getAttribute?.('data-chatgpt-search-message-ids') ||
            messageNode?.id || '';
          const turn = last?.matches?.(turnSelector) ? last : last?.closest(turnSelector);
          const actionScope = last?.closest?.('[data-turn-key]') || turn;
          const turnState = (actionScope?.querySelector('[data-talvt-turn-state]')
            ?.getAttribute('data-talvt-turn-state') || '').toLowerCase();
          const streaming = stopControl ||
            !!last?.querySelector('.streaming-animation') ||
            (turnState !== '' && turnState !== 'complete');
          const complete = !streaming && !!actionScope?.querySelector(
            '[aria-label="Response actions"], [data-testid="copy-turn-action-button"], ' +
            'button[aria-label="Regenerate response"], button[aria-label="Rate response"], ' +
            '.turn-action-controls button[aria-label="Copy"], ' +
            '.turn-action-controls button[aria-label="Read aloud"], ' +
            '.turn-action-controls button[aria-label="Feedback"], ' +
            '.turn-action-controls button[aria-label="More actions"], ' +
            '.turn-action-controls button[aria-label="Share"]');
          const visible = element => {
            if (!element) return false;
            const style = getComputedStyle(element);
            return style.visibility !== 'hidden' && style.display !== 'none' &&
              !!(element.offsetWidth || element.offsetHeight || element.getClientRects().length);
          };
          const throttlePattern =
            /you.ve reached (the|your) limit|too many requests|requests too quickly|temporarily (limited|restricted)|rate limit|try again later|please wait (a )?few minutes|unusual activity/;
          const notices = [...document.querySelectorAll(
            '[role="dialog"], [role="alert"], [role="status"], [aria-live="assertive"], [data-testid*="toast"], [class*="toast"], [data-testid*="error"]')];
          const throttleNotice = notices.find(element =>
            visible(element) && throttlePattern.test((element.innerText || '').toLowerCase()));
          const login = location.href.toLowerCase().includes('/auth/') ||
            location.href.toLowerCase().includes('/login');
          const userCount = messagesFor('user').length;
          const composer = [...document.querySelectorAll(
            '#prompt-textarea, textarea[data-testid="prompt-textarea"], textarea[data-id="root"], form textarea, form [contenteditable="true"]')]
            .find(visible);
          const composerText = composer
            ? (('value' in composer ? composer.value : (composer.innerText || composer.textContent || '')) || '')
            : '';
          return JSON.stringify({
            streaming,
            complete,
            text,
            blocked: !!throttleNotice,
            blockReason: (throttleNotice?.innerText || '').trim().slice(0, 300),
            login,
            count:assistant.length,
            userCount,
            composerChars:composerText.trim().length,
            codeBlocks:last?.querySelectorAll('pre').length || 0,
            signature:last ? `${messageId}|${text.length}|${(hash >>> 0).toString(16)}` : '',
            path:location.pathname
          });
        })()
        """;

    public const string StatusSnapshotScript =
        """
        (() => {
          const visible = element => {
            if (!element) return false;
            const style = getComputedStyle(element);
            return style.visibility !== 'hidden' && style.display !== 'none' &&
              !!(element.offsetWidth || element.offsetHeight || element.getClientRects().length);
          };
          const turnSelector =
            'article[data-testid^="conversation-turn-"], section[data-turn], [data-turn-id-container], ' +
            '[data-chatgpt-search-unit-key$=":assistant"], [data-chatgpt-search-unit-key$=":user"], ' +
            '[data-content-search-unit-key$=":assistant"], [data-content-search-unit-key$=":user"]';
          const roleOf = turn => {
            const unitKey = (
              turn.getAttribute?.('data-chatgpt-search-unit-key') ||
              turn.getAttribute?.('data-content-search-unit-key') ||
              '').toLowerCase();
            if (unitKey.endsWith(':assistant')) return 'assistant';
            if (unitKey.endsWith(':user')) return 'user';
            const explicit = (
              turn.getAttribute?.('data-turn') ||
              turn.getAttribute?.('data-message-author-role') ||
              turn.getAttribute?.('data-conversation-role') ||
              turn.querySelector?.('[data-message-author-role]')?.getAttribute('data-message-author-role') ||
              '').toLowerCase();
            if (explicit === 'assistant' || explicit === 'user') return explicit;
            if (turn.matches?.('[data-user-message-bubble="true"]')) return 'user';
            const nestedAssistantUnit = turn.querySelector?.(
              '[data-chatgpt-search-unit-key$=":assistant"], [data-content-search-unit-key$=":assistant"]');
            const nestedUserUnit = turn.querySelector?.(
              '[data-chatgpt-search-unit-key$=":user"], [data-content-search-unit-key$=":user"]');
            if (nestedAssistantUnit && nestedUserUnit) return '';
            if (nestedAssistantUnit) return 'assistant';
            if (nestedUserUnit) return 'user';
            const conversationRoleElement = turn.querySelector?.('[data-conversation-role]');
            const conversationRole = (
              conversationRoleElement?.getAttribute('data-conversation-role') || '').toLowerCase();
            if (conversationRole === 'assistant' || conversationRole === 'user') {
              return conversationRole;
            }
            const heading = [...(turn.querySelectorAll?.('h1,h2,h3,h4,h5,h6') || [])]
              .map(element => (element.innerText || element.textContent || '').replace(/\s+/g, ' ').trim())
              .find(Boolean) || '';
            if (/^(chatgpt|assistant)\s+said:?$/i.test(heading)) return 'assistant';
            if (/^(you|user)\s+said:?$/i.test(heading)) return 'user';
            if (turn.querySelector?.(
                '[aria-label="Response actions"], [data-testid="copy-turn-action-button"], ' +
                '.turn-action-controls, button[aria-label="Regenerate response"]')) {
              return 'assistant';
            }
            return '';
          };
          const messagesFor = role => {
            const nodes = [];
            document.querySelectorAll(`[data-message-author-role="${role}"]`).forEach(node =>
              nodes.push(node.closest(turnSelector) || node));
            document.querySelectorAll(turnSelector).forEach(turn => {
              if (roleOf(turn) === role) {
                nodes.push(
                  turn.closest(`[data-chatgpt-search-unit-key$=":${role}"]`) || turn);
              }
            });
            return [...new Set(nodes)].sort((left, right) =>
              left === right ? 0 :
              left.compareDocumentPosition(right) & Node.DOCUMENT_POSITION_FOLLOWING ? -1 : 1);
          };
          const stopControl = !!document.querySelector(
            '[data-testid="stop-button"], button[aria-label="Stop"], button[aria-label*="Stop generating"], button[aria-label*="Stop streaming"], button[aria-label*="Stop response"]');
          const assistant = messagesFor('assistant');
          const turns = [...document.querySelectorAll(turnSelector)];
          const lastTurn = turns.at(-1);
          if (stopControl && lastTurn && roleOf(lastTurn) !== 'user' && !assistant.includes(lastTurn)) {
            assistant.push(lastTurn);
          }
          const current = assistant.at(-1);
          const textNode = current?.querySelector(
            '[data-markdown-text-style="assistant-message"], ' +
            '[data-testid="conversation-turn-content"], .markdown, [class*="markdown"]') || current;
          // Keep snapshot signatures identical to final response extraction.
          const text = (textNode?.textContent || '').trim();
          let hash = 2166136261;
          for (let index = 0; index < text.length; index++) {
            hash ^= text.charCodeAt(index);
            hash = Math.imul(hash, 16777619);
          }
          const messageNode =
            current?.querySelector?.('[data-message-author-role="assistant"]') || current;
          const messageId =
            messageNode?.getAttribute?.('data-message-id') ||
            messageNode?.getAttribute?.('data-chatgpt-search-message-ids') ||
            messageNode?.id || '';
          const turn = current?.matches?.(turnSelector) ? current : current?.closest(turnSelector);
          const actionScope = current?.closest?.('[data-turn-key]') || turn;
          const turnState = (actionScope?.querySelector('[data-talvt-turn-state]')
            ?.getAttribute('data-talvt-turn-state') || '').toLowerCase();
          const streaming = stopControl || !!current?.querySelector('.streaming-animation') ||
            (turnState !== '' && turnState !== 'complete');
          const complete = !streaming && !!actionScope?.querySelector(
            '[aria-label="Response actions"], [data-testid="copy-turn-action-button"], ' +
            'button[aria-label="Regenerate response"], button[aria-label="Rate response"], ' +
            '.turn-action-controls button[aria-label="Copy"], ' +
            '.turn-action-controls button[aria-label="Read aloud"], ' +
            '.turn-action-controls button[aria-label="Feedback"], ' +
            '.turn-action-controls button[aria-label="More actions"], ' +
            '.turn-action-controls button[aria-label="Share"]');
          const throttlePattern =
            /you.ve reached (the|your) limit|too many requests|requests too quickly|temporarily (limited|restricted)|rate limit|try again later|please wait (a )?few minutes|unusual activity/;
          const notices = [...document.querySelectorAll(
            '[role="dialog"], [role="alert"], [role="status"], [aria-live="assertive"], [data-testid*="toast"], [class*="toast"], [data-testid*="error"]')];
          const throttleNotice = notices.find(element =>
            visible(element) && throttlePattern.test((element.innerText || '').toLowerCase()));
          const composer = [...document.querySelectorAll(
            '#prompt-textarea, textarea[data-testid="prompt-textarea"], textarea[data-id="root"], form textarea, form [contenteditable="true"]')]
            .find(visible);
          const composerText = composer
            ? (('value' in composer ? composer.value : (composer.innerText || composer.textContent || '')) || '')
            : '';
          const path = location.pathname;
          return JSON.stringify({
            count:assistant.length,
            userCount:messagesFor('user').length,
            len:text.length,
            streaming,
            complete,
            codeBlocks:current?.querySelectorAll('pre').length || 0,
            sig:current ? `${messageId}|${text.length}|${(hash >>> 0).toString(16)}` : '',
            path,
            composerChars:composerText.trim().length,
            blocked:!!throttleNotice,
            blockReason:(throttleNotice?.innerText || '').trim().slice(0, 300),
            login:path.toLowerCase().includes('/auth/') || path.toLowerCase().includes('/login')
          });
        })()
        """;

    public const string SanitizedSnapshotScript =
        """
        (() => {
          const clone = document.documentElement.cloneNode(true);
          clone.querySelectorAll('script,style,noscript,svg,canvas').forEach(x => x.remove());
          clone.querySelectorAll('input,textarea').forEach(x => {
            x.removeAttribute('value'); x.textContent = '';
          });
          clone.querySelectorAll('[contenteditable="true"]').forEach(x => x.textContent = '[redacted composer]');
          clone.querySelectorAll('[data-message-author-role="user"]').forEach(x => x.textContent = '[redacted user message]');
          return '<!doctype html>' + clone.outerHTML.slice(0, 750000);
        })()
        """;
}
