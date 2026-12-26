# Live RTMP publishing

`SocketJack.Net.NarrowBandAudioVideoTransport` publishes one live stream to an RTMP v3 ingest endpoint. Use RTMPS with a trusted server certificate and a per-stream key. Plain RTMP is restricted to literal loopback addresses for local integration tests. Keep the full endpoint out of logs and encoder arguments.

```csharp
using var publisher = await NarrowBandAudioVideoTransport.ConnectAsync(endpoint, stop);
await publisher.PublishFlvAsync(encoderOutput, cancellationToken: stop);
```

Pass an FLV v1 stream from a local encoder. It may contain AVC without B frames, AAC, or both. The publisher validates lengths, strips encoder metadata and sends complete audio and video messages immediately. It does not transcode. The caller owns the encoder and input stream and should close them on cancellation. Start a new stream with fresh codec headers and a keyframe after disconnection.

For screen sharing, call `VideoFrameBuffer.Update` on capture. The buffer owns one copy and coalesces pending changes. Drain it with `TryCopyTo` before encoding. Pass `refresh: true` for periodic decoder heartbeats. When feeding sparse pictures to a constant-rate encoder, pass a `videoTimeMs` callback returning one capture timestamp per picture on the audio clock. Never drop encoded predictive frames.

For a receiver supporting Enhanced RTMP, send a video-only FLV stream and call `SendOpusAsync` with one raw 48 kHz stereo Opus packet per timestamp. The publisher sends the Opus sequence header before the first packet. Use a single producer per track and await each write. Select either Opus or AAC at session setup.

An optional `SendChangesAsync` call writes the AMF0 strings `onSurfaceChange` and a base64 batch on the same stream. Each application-defined update has a 16-bit big-endian length, is at most 8192 bytes and must fit with its prefix in a 16384-byte batch. Only send after the receiver has the reference picture. A receiver that skips these events still gets standard video. Bound the rate of optional updates to leave capacity for audio and video.
