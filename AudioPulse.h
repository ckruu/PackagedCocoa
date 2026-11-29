#pragma once

#include "stdafx.h"

struct IMMDeviceEnumerator;
struct IAudioClient;
struct IAudioCaptureClient;

// Which part of the spectrum drives the beat envelope.
enum class AudioBand
{
	Bass,
	Mid,
	Treble,
	Full,
};

// Captures the Windows audio output (WASAPI loopback) and computes a 0..1 beat
// envelope for the Music Pulse effect: band energy above the rolling average
// triggers an instant attack, then the envelope decays exponentially.
// Runs its own thread; only alive while the Music Pulse mode is active.
class AudioPulse
{
public:
	AudioPulse() = default;
	~AudioPulse() { Stop(); }

	AudioPulse(const AudioPulse&) = delete;
	AudioPulse& operator=(const AudioPulse&) = delete;

	bool Start();
	void Stop();

	// Current smoothed envelope in [0, 1] (intensity already applied).
	float Level() const { return m_level.load(std::memory_order_relaxed); }

	// Envelope decay half-life in milliseconds (scaled by the Speed slider).
	void SetDecay(float decayMs) { m_decayMs.store(std::max(60.0f, decayMs), std::memory_order_relaxed); }

	// Spectrum band the envelope follows (bass / mid / treble / full).
	void SetBand(AudioBand band) { m_band.store(band, std::memory_order_relaxed); }

	// Output gain on the envelope in [0.25, 2.0]; 1.0 = neutral.
	void SetIntensity(float intensity) { m_intensity.store(std::min(2.0f, std::max(0.25f, intensity)), std::memory_order_relaxed); }

	// Envelope slew in [0, 1]; 0 = instant (raw), 1 = very fluid.
	void SetSmooth(float smooth) { m_smooth.store(std::min(1.0f, std::max(0.0f, smooth)), std::memory_order_relaxed); }

	static AudioBand ParseBand(const std::wstring& name)
	{
		std::wstring lowered(name);
		std::transform(lowered.begin(), lowered.end(), lowered.begin(), ::towlower);
		if (lowered == L"mid")		return AudioBand::Mid;
		if (lowered == L"treble")	return AudioBand::Treble;
		if (lowered == L"full")		return AudioBand::Full;
		return AudioBand::Bass;
	}

private:
	void CaptureThread();
	bool OpenEndpoint();
	void CloseEndpoint();
	void ProcessChunk(const BYTE* data, UINT32 frameCount, DWORD chunkMs);

	std::thread m_thread;
	volatile bool m_running = false;

	std::atomic<float> m_level{ 0.0f };      // smoothed, intensity-scaled output
	std::atomic<float> m_rawLevel{ 0.0f };   // pre-slew envelope
	std::atomic<float> m_decayMs{ 350.0f };
	std::atomic<AudioBand> m_band{ AudioBand::Bass };
	std::atomic<float> m_intensity{ 1.0f };
	std::atomic<float> m_smooth{ 0.5f };

	// Capture objects (touched only by the audio thread).
	IMMDeviceEnumerator* m_deviceEnumerator = nullptr;
	IAudioClient* m_audioClient = nullptr;
	IAudioCaptureClient* m_captureClient = nullptr;
	std::wstring m_deviceId;
	int m_channels = 2;
	DWORD m_sampleRate = 48000;
	bool m_isFloat = true; // mix format sample type
};
