param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\tests\VoicePipe.Tests\Fixtures')
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Speech
[IO.Directory]::CreateDirectory($OutputDirectory) | Out-Null
$format = [System.Speech.AudioFormat.SpeechAudioFormatInfo]::new(
    48000,
    [System.Speech.AudioFormat.AudioBitsPerSample]::Sixteen,
    [System.Speech.AudioFormat.AudioChannel]::Mono)
$synth = [System.Speech.Synthesis.SpeechSynthesizer]::new()
try {
    $synth.SelectVoice('Microsoft Zira Desktop')
    $synth.Rate = 0
    $synth.Volume = 80
    $fixtures = @{
        'near-end-speech.wav' = 'Please keep my voice clear while the other speaker is talking. The quick brown fox jumps over the lazy dog. We are checking quiet words, sharp consonants, and the ends of sentences. A good echo canceller removes the loudspeaker but preserves the person near the microphone. Repeat this sentence without losing any words.'
        'far-end-speech.wav' = 'This is the remote participant speaking through a loudspeaker. The discussion continues while another person answers. Today we review the sound quality of a small meeting room. Music and voices can overlap, but clear communication is still important. The test signal continues at a steady level for the entire conversation.'
    }
    foreach ($item in $fixtures.GetEnumerator()) {
        $path = Join-Path $OutputDirectory $item.Key
        if (Test-Path -LiteralPath $path) { throw "Fixture already exists: $path" }
        $synth.SetOutputToWaveFile($path, $format)
        $synth.Speak($item.Value)
        $synth.SetOutputToNull()
    }
}
finally { $synth.Dispose() }
