# Phase 13: Renderer-neutral wavetable synth

`WavetableSynth` is an asset-free `IInstrumentRenderer` backend with four presets: `AnalogMorph`, `Glass`, `Hollow`, and `Sub`. A project selects it only through a render binding, so composition and arrangement data remain unchanged when switching from FluidSynth, samples, or another future renderer.

The engine builds fixed 2,048-sample triangle and saw tables at harmonic levels 1 through 512. Each voice chooses the richest table below Nyquist, linearly interpolates within that table, morphs between waves, and uses seeded stereo phase, detuning, polyphony limits, attack, and release. Renderer provenance includes an implementation hash and canonical parameter hash.

This slice intentionally excludes user waveform import, filters, modulation matrices, MPE, and oversampling. Those can be added to this backend without changing song structure.
