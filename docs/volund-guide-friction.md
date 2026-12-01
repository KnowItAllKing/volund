# Glider Integration Notes

These notes capture a few practical lessons uncovered while building the Glider example:

- **Share one compiled step:** Use the exact same compiled movement step in both `Glider.Rule` and your `Volund.Testing` unit tests so tests exercise the code you actually ship.
- **Check shallow water in the game adapter:** Swim depth and the swimming branch use different thresholds, and exiting water includes a swim-exit grace period. Read shallow-water contact directly in your game adapter if your mechanic shouldn't run while wading.
- **Handle all three start outcomes separately:** When starting a paid lease, handle `Started`, `EndedImmediately`, and `Refused` as distinct cases. A gate can veto a claim before payment runs, a payment callback can decline, and even after admission succeeds, a callback can end the lease before `Start` returns. Keep the lease reference only when the result is `Started`.
- **Account for wind differently in `Walk` vs. `Drive`:** A `Walk` command automatically receives Volund's walking wind response, while a `Drive` command chooses whether and how to apply the measured wind acceleration.
- **Read frame data immediately:** The `Frame` passed into your step callback is short-lived. Finish reading any contacts and wind contributions before returning from the step.
