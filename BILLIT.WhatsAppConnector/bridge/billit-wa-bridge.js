const fs = require('fs');
const readline = require('readline');

// ---------------------------------------------------------------------------
// STDOUT PROTOCOL GUARD — must run BEFORE requiring baileys/libsignal.
//
// The C# host treats every line on this process's stdout as one JSON protocol
// message (see sendJson() below). Some dependencies pulled in by
// @whiskeysockets/baileys — notably libsignal-node's session_record.js, which
// calls console.info("Opening session:", session) / console.info("Closing
// session:", session) / console.warn(...) directly — bypass the pino logger
// entirely and write raw, multi-line util.inspect() dumps straight to
// stdout. That corrupts the protocol stream and spams
// System.Text.Json.JsonReaderException on the C# side for every line of the
// dump (buffers, key material metadata, etc.).
//
// Fix: only console.log(<single-line JSON that looks like {"event":...}>) is
// allowed to reach real stdout. Anything else — including any future
// dependency that decides to log this way — is redirected to stderr, where
// the C# host already just logs it as a diagnostic line and never parses it.
// ---------------------------------------------------------------------------
const realStdoutWrite = process.stdout.write.bind(process.stdout);

function looksLikeProtocolJson(args) {
    if (args.length !== 1 || typeof args[0] !== 'string') return false;
    const s = args[0].trim();
    return s.length > 1 && s[0] === '{' && s[s.length - 1] === '}';
}

function guardConsoleMethod(methodName) {
    const original = console[methodName];
    console[methodName] = (...args) => {
        if (looksLikeProtocolJson(args)) {
            realStdoutWrite(args[0] + '\n');
        } else {
            // Redirect anything that isn't our own protocol JSON to stderr so it
            // never reaches the C# JSON parser, but is still visible for debugging.
            process.stderr.write(`[bridge:${methodName}] ` + args.map(a =>
                typeof a === 'string' ? a : require('util').inspect(a, { depth: 3 })
            ).join(' ') + '\n');
        }
    };
    return original;
}

// console.log is our own sendJson() channel; console.info/warn are the ones
// observed leaking raw objects from libsignal-node. Guard all three the same
// way so any of them is safe regardless of which one a dependency uses.
guardConsoleMethod('log');
guardConsoleMethod('info');
guardConsoleMethod('warn');
// console.error already goes to stderr by default in Node — left untouched.

const path = require('path');
const util = require('util');
const pino = require('pino');

let baileysModulePromise = null;
function getBaileys() {
    if (!baileysModulePromise) {
        baileysModulePromise = import('@whiskeysockets/baileys');
    }
    return baileysModulePromise;
}

function logStderr(msg) {
    process.stderr.write(`[bridge] ${msg}\n`);
}

// Parse --session-dir argument
const args = process.argv.slice(2);
let sessionDir = './session';
const sessionDirArg = args.find(a => a.startsWith('--session-dir='));
if (sessionDirArg) {
    sessionDir = sessionDirArg.slice('--session-dir='.length).replace(/^"|"$/g, '');
}

let sock = null;
let isStarted = false;
let reconnectAttempts = 0;

// Pino logger set to silent so stdout remains clean JSON
const logger = pino({ level: 'silent' });

function sendJson(obj) {
    console.log(JSON.stringify(obj));
}

function clearSessionDir(dir) {
    try {
        if (fs.existsSync(dir)) {
            const files = fs.readdirSync(dir);
            for (const file of files) {
                try {
                    fs.unlinkSync(path.join(dir, file));
                } catch (e) { /* ignore locked files */ }
            }
        }
    } catch (e) { /* ignore */ }
}

process.on('uncaughtException', (err) => {
    sendJson({ event: 'error', message: 'UncaughtException: ' + (err ? err.message : 'unknown') });
});

process.on('unhandledRejection', (reason) => {
    sendJson({ event: 'error', message: 'UnhandledRejection: ' + (reason ? (reason.message || reason) : 'unknown') });
});

async function startSession() {
    if (isStarted) return;
    isStarted = true;

    try {
        // Clean up any stale socket instance
        if (sock) {
            try { sock.ev.removeAllListeners(); } catch (e) { }
            try { sock.end(); } catch (e) { }
            sock = null;
        }

        const baileys = await getBaileys();
        const makeWASocket = baileys.makeWASocket || baileys.default;
        const {
            useMultiFileAuthState,
            DisconnectReason,
            Browsers,
            fetchLatestWaWebVersion,
            fetchLatestBaileysVersion,
            makeCacheableSignalKeyStore
        } = baileys;

        const { state, saveCreds } = await useMultiFileAuthState(sessionDir);

        let version = [2, 3000, 1061047659];
        try {
            const webVer = await Promise.race([
                fetchLatestWaWebVersion(),
                new Promise((_, reject) => setTimeout(() => reject(new Error('wa-web version timeout')), 6000))
            ]);
            if (webVer && Array.isArray(webVer.version) && webVer.isLatest) {
                version = webVer.version;
            } else {
                const bailVer = await Promise.race([
                    fetchLatestBaileysVersion(),
                    new Promise((_, reject) => setTimeout(() => reject(new Error('baileys version timeout')), 6000))
                ]);
                if (bailVer && Array.isArray(bailVer.version)) {
                    version = bailVer.version;
                }
            }
        } catch (vErr) {
            logStderr(`Version fetch fallback (${vErr?.message || vErr}), using ${JSON.stringify(version)}`);
        }

        logStderr(`Starting Baileys v7 socket (WA Web ${version.join('.')})`);

        sock = makeWASocket({
            version,
            auth: {
                creds: state.creds,
                keys: makeCacheableSignalKeyStore(state.keys, logger)
            },
            printQRInTerminal: false,
            logger: logger,
            browser: Browsers.windows('Desktop'),
            syncFullHistory: false, // Prevents memory bloat & timeouts
            markOnlineOnConnect: false,
            generateHighQualityLinkPreview: false,
            enableAutoSessionRecreation: true,
            connectTimeoutMs: 60000,
            defaultQueryTimeoutMs: 60000,
            keepAliveIntervalMs: 25000,
            emitOwnEvents: false,
            getMessage: async () => undefined
        });

        sock.ev.on('creds.update', saveCreds);

        sock.ev.on('connection.update', (update) => {
            const { connection, lastDisconnect, qr } = update;

            if (qr) {
                require('qrcode').toDataURL(qr, (err, url) => {
                    if (!err && url) {
                        const b64 = url.replace(/^data:image\/png;base64,/, "");
                        sendJson({ event: 'qr', qrBase64: b64 });
                    }
                });
            }

            if (connection === 'close') {
                const statusCode = lastDisconnect?.error?.output?.statusCode;
                const errMessage = lastDisconnect?.error?.message || 'Connection closed';
                sendJson({ event: 'error', message: `Baileys connection closed. Reason: ${errMessage} (Status Code: ${statusCode})` });

                const isLoggedOut = (statusCode === DisconnectReason.loggedOut || statusCode === 401);

                if (isLoggedOut) {
                    // Actual WhatsApp logout (user unlinked device from phone)
                    clearSessionDir(sessionDir);
                    sendJson({ event: 'logged_out', message: 'WhatsApp session unlinked from phone.' });
                    isStarted = false;
                    reconnectAttempts = 0;
                    // Automatically restart session after 3s to emit a fresh QR code
                    setTimeout(() => {
                        startSession();
                    }, 3000);
                    return;
                }

                // Any other status code (515 restartRequired, 428 connectionClosed, 408 timedOut, network blips):
                // DO NOT DELETE CREDENTIALS. Reconnect with exponential backoff!
                reconnectAttempts++;
                const delayMs = Math.min(30000, Math.max(2000, reconnectAttempts * 3000));

                sendJson({
                    event: 'disconnected',
                    reason: `Connection interrupted (${errMessage}). Reconnecting in ${Math.round(delayMs / 1000)}s...`
                });

                if (sock) {
                    try { sock.ev.removeAllListeners(); } catch (e) { }
                    try { sock.end(); } catch (e) { }
                    sock = null;
                }

                isStarted = false;
                setTimeout(startSession, delayMs);
            } else if (connection === 'open') {
                reconnectAttempts = 0;
                const rawId = sock?.user?.id || '';
                const number = rawId.split(':')[0] + '@s.whatsapp.net';
                sendJson({ event: 'connected', number: '+' + number.split('@')[0] });
            }
        });

    } catch (err) {
        isStarted = false;
        sendJson({ event: 'error', message: err ? err.message : 'Unknown bridge start error' });
        // Retry with backoff if initialization fails
        reconnectAttempts++;
        const retryDelay = Math.min(30000, reconnectAttempts * 4000);
        setTimeout(startSession, retryDelay);
    }
}

async function resolveTargetJid(to) {
    let digits = String(to || '').replace(/[^0-9]/g, '');
    if (digits.startsWith('0') && digits.length === 11) {
        digits = digits.slice(1);
    }
    if (digits.length === 10) {
        digits = '91' + digits;
    }
    if (digits.length < 10 || digits.length > 15) {
        return { error: `Invalid recipient phone number '${to}'. Expected 10 to 15 digits.` };
    }

    const fallbackJid = digits + '@s.whatsapp.net';
    try {
        if (typeof sock.onWhatsApp === 'function') {
            const lookup = await sock.onWhatsApp(digits);
            if (Array.isArray(lookup) && lookup.length > 0) {
                const entry = lookup[0];
                if (entry && entry.exists === false) {
                    return { error: `The number +${digits} is not registered on WhatsApp.` };
                }
                if (entry && entry.jid) {
                    return { jid: entry.jid };
                }
            }
        }
    } catch (_) {
        // Transient lookup errors should not block actual message dispatch; fall back to standard JID.
    }

    return { jid: fallbackJid };
}

async function sendText(messageLogId, to, message) {
    if (!sock) {
        sendJson({ event: 'send-result', messageLogId, success: false, error: 'Socket not initialized' });
        return;
    }

    const target = await resolveTargetJid(to);
    if (target.error) {
        sendJson({ event: 'send-result', messageLogId, success: false, error: target.error });
        return;
    }

    try {
        const msg = await sock.sendMessage(target.jid, { text: message });
        sendJson({ event: 'send-result', messageLogId, success: true, messageId: msg?.key?.id || null });
    } catch (err) {
        const code = err?.output?.statusCode || err?.statusCode || '';
        const errDetail = err?.output?.payload?.message || err?.message || String(err);
        logStderr(`sendText error (logId=${messageLogId}, jid=${target.jid}, code=${code}): ${errDetail} data=${util.inspect(err?.data, { depth: 2 })}`);
        sendJson({ event: 'send-result', messageLogId, success: false, error: errDetail });
    }
}

async function sendDocument(messageLogId, to, caption, fileBase64, fileName) {
    if (!sock) {
        sendJson({ event: 'send-result', messageLogId, success: false, error: 'Socket not initialized' });
        return;
    }

    const target = await resolveTargetJid(to);
    if (target.error) {
        sendJson({ event: 'send-result', messageLogId, success: false, error: target.error });
        return;
    }

    try {
        const buffer = Buffer.from(fileBase64, 'base64');
        const msg = await sock.sendMessage(target.jid, {
            document: buffer,
            mimetype: 'application/pdf',
            fileName: fileName || 'Invoice.pdf',
            ...(caption ? { caption } : {})
        });
        sendJson({ event: 'send-result', messageLogId, success: true, messageId: msg?.key?.id || null });
    } catch (err) {
        const code = err?.output?.statusCode || err?.statusCode || '';
        const errDetail = err?.output?.payload?.message || err?.message || String(err);
        logStderr(`sendDocument error (logId=${messageLogId}, jid=${target.jid}, code=${code}): ${errDetail} data=${util.inspect(err?.data, { depth: 2 })}`);
        sendJson({ event: 'send-result', messageLogId, success: false, error: errDetail });
    }
}

// Listen to stdin
const rl = readline.createInterface({
    input: process.stdin,
    output: process.stdout,
    terminal: false
});

rl.on('line', async (line) => {
    if (!line || line.trim() === '') return;

    try {
        const payload = JSON.parse(line);
        switch (payload.cmd) {
            case 'start':
                reconnectAttempts = 0;
                startSession();
                break;
            case 'send-text':
                await sendText(payload.messageLogId, payload.to, payload.message);
                break;
            case 'send-document':
                await sendDocument(payload.messageLogId, payload.to, payload.caption, payload.fileBase64, payload.fileName);
                break;
            case 'end':
            case 'disconnect':
                // Gracefully close connection while PRESERVING session credentials
                // Next startup will auto-reconnect without needing a new QR scan
                if (sock) {
                    try { sock.ev.removeAllListeners(); } catch (e) { }
                    try { sock.end(); } catch (e) { }
                    sock = null;
                }
                isStarted = false;
                process.exit(0);
                break;
            case 'logout':
                // Permanently destroy session — user wants to switch account / re-scan QR
                try {
                    if (sock) {
                        try { await sock.logout(); } catch (e) { }
                        try { sock.ev.removeAllListeners(); } catch (e) { }
                        try { sock.end(); } catch (e) { }
                        sock = null;
                    }
                    clearSessionDir(sessionDir);
                    sendJson({ event: 'logged_out', message: 'WhatsApp session unlinked. Ready for new QR scan.' });
                } catch (e) {
                    sendJson({ event: 'error', message: 'Logout error: ' + (e ? e.message : 'unknown') });
                }
                // Restart to immediately generate a fresh QR code
                isStarted = false;
                reconnectAttempts = 0;
                setTimeout(startSession, 1500);
                break;
        }
    } catch (err) {
        sendJson({ event: 'error', message: `Failed to process command: ${err.message}` });
    }
});

// Exit gracefully when parent process closes stdin
rl.on('close', () => {
    process.exit(0);
});

// Start immediately if you prefer, or wait for 'start' command from C#
// SessionManager.cs sends 'start' immediately after process launch.