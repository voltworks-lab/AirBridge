# Changelog

## 2.0.0

Bug-fix release for the connection, trust and UI issues found in 1.0.0.

### Connection & pairing
- **Automatic connect-back in both directions.** Whichever device starts the connection, the other one now connects back on its own within a few seconds (retried every 20 s instead of once per session).
- **Mutual trust exchange.** Each app offers its trust token to the other over an authenticated connection, so reconnects no longer need the rotating PIN.
- **Forget is now mutual.** Forgetting a device on either app removes it from the trust store on both sides, drops its IP trust and lockout state, and clears the saved connection on the peer.
- **No lockout from automatic checks.** Only actual PIN guesses count toward the lockout; trust-only probes with an empty PIN never lock a device out.
- **A rejected PIN is never retried** and is dropped from storage. Lockout (`429`) now shows a clear "wait N seconds" message.

### User interface
- Queued-file names were rendered in system black and were invisible on the dark theme; they now follow the theme.
- The QR scanner is forced to portrait instead of following the sensor into landscape.
- Tapping a nearby device without a PIN no longer fires a request that is bound to fail; the PIN field is focused instead.

## 1.0.0

- First public release: Android ↔ Windows Wi-Fi/hotspot transfer, PIN and QR pairing, multi-stream turbo engine, discovery, browser fallback, light/dark themes.
- Fast app shutdown: closing no longer waits for the Wi-Fi profile restore (0.2 s typical, 1.8 s worst case instead of 10-15 s).
