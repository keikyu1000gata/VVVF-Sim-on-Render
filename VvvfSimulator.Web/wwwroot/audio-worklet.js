class StreamAudioProcessor extends AudioWorkletProcessor {
  constructor() {
    super();
    this.capacity = sampleRate * 2;
    this.buffer = new Float32Array(this.capacity);
    this.writeIdx = 0;
    this.readIdx = 0;
    this.available = 0;
    this.prebufferSamples = Math.floor(sampleRate * 0.08);
    this.maxDelaySamples = Math.floor(sampleRate * 0.28);
    this.targetSamples = Math.floor(sampleRate * 0.10);
    this.buffering = true;
    this.gain = 0.8;
    this.lastSample = 0;

    this.port.onmessage = (e) => {
      const msg = e.data;
      if (msg.type === "samples") {
        const samples = msg.samples;
        if (this.available + samples.length > this.capacity) {
          const drop = (this.available + samples.length) - this.capacity;
          this.readIdx = (this.readIdx + drop) % this.capacity;
          this.available -= drop;
        }
        for (let i = 0; i < samples.length; i++) {
          this.buffer[this.writeIdx] = samples[i];
          this.writeIdx = (this.writeIdx + 1) % this.capacity;
        }
        this.available += samples.length;

        if (this.available > this.maxDelaySamples) {
          const skip = this.available - this.targetSamples;
          this.readIdx = (this.readIdx + skip) % this.capacity;
          this.available -= skip;
        }
      } else if (msg.type === "gain") {
        this.gain = msg.value;
      } else if (msg.type === "clear") {
        this.readIdx = 0;
        this.writeIdx = 0;
        this.available = 0;
        this.buffering = true;
        this.lastSample = 0;
      }
    };
  }

  process(inputs, outputs) {
    const channels = outputs[0];
    if (!channels || channels.length === 0) return true;
    const out = channels[0];

    if (this.buffering) {
      if (this.available >= this.prebufferSamples) {
        this.buffering = false;
      } else {
        out.fill(0);
        for (let c = 1; c < channels.length; c++) channels[c].set(out);
        return true;
      }
    }

    if (this.available < out.length) {
      for (let i = 0; i < out.length; i++) {
        if (this.available > 0) {
          this.lastSample = this.buffer[this.readIdx] * this.gain;
          this.readIdx = (this.readIdx + 1) % this.capacity;
          this.available--;
          out[i] = this.lastSample;
        } else {
          this.lastSample *= 0.92;
          out[i] = this.lastSample;
        }
      }
      this.buffering = true;
    } else {
      for (let i = 0; i < out.length; i++) {
        const s = this.buffer[this.readIdx] * this.gain;
        this.readIdx = (this.readIdx + 1) % this.capacity;
        out[i] = s;
      }
      this.available -= out.length;
      this.lastSample = out[out.length - 1];
    }

    for (let c = 1; c < channels.length; c++) channels[c].set(out);
    return true;
  }
}

registerProcessor("stream-audio-processor", StreamAudioProcessor);
