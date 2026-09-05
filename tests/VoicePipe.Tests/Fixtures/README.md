# Offline AEC speech fixtures

These PCM WAV files were generated on 2026-09-05 using the Windows `Microsoft Zira Desktop` speech synthesizer and the original test prose in `tools/generate-aec-speech-fixtures.ps1`.

No microphone was recorded, no sound was played to a speaker, and no audio/text was submitted to an external service. The fixtures are deterministic inputs to the native double-talk regression, not recordings of actual users and not physical acoustic acceptance data.

Format: 48,000 Hz, mono, signed 16-bit PCM. Tests repeat the supplied remote/near-end signals in memory and apply a known linear echo delay. A known near-end waveform allows a delay-aligned projection/correlation check during continuing remote speech; this is not MOS and does not claim universal speech quality.

SHA-256:

- `far-end-speech.wav`: `56CB8E3E60C199DC1CC52BE7818F43EE108A7B355D3CC18958BD23D259FD2415`
- `near-end-speech.wav`: `A792F56298F193FA9190BA8E3794F16600E27123245886DD5539C7CAD99FE7C9`

The generation script refuses to overwrite existing fixtures. Reproduction requires the named Windows speech voice; running the existing tests only requires the committed WAV files, not the synthesizer.
