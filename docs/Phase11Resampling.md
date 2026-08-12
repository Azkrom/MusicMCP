# Phase 11: Band-limited resampling and loop transitions

Phase 11 replaces linear pitch/rate conversion in audio clips and `LayeredSampler` with one deterministic, 16-tap Hann-windowed sinc interpolator. Its cutoff follows the source increment, so downsampling attenuates content above the destination Nyquist limit instead of folding it into aliases.

Sampler bindings may set `LoopCrossfadeMs` from 0 through 500. The renderer applies a raised-cosine blend between the loop tail and head, capped at half the loop length. Rendering remains block-streamed, seek-resettable, and block-size deterministic; project schema 0.3 does not change.

This is deliberately not a mastering-grade variable-rate resampler. A later quality tier can add a longer polyphase kernel behind the same audio-block contract.
