#include "stdafx.h"
#include "AudioPulse.h"

#include <audioclient.h>
#include <mmdeviceapi.h>
#include <functiondiscoverykeys_devpkey.h>

#pragma comment(lib, "ole32.lib")

namespace
{
	constexpr float BASS_LOW_PASS_HZ = 150.0f;   // bass band cut-off
	constexpr float MID_LOW_PASS_HZ = 2000.0f;   // mid band upper cut-off
	constexpr float BEAT_THRESHOLD = 1.4f;       // envelope energy vs rolling average
	constexpr float BEAT_FLOOR = 1e-6f;          // ignore near-silence
	constexpr float MIN_LEVEL = 0.0f;            // no enforced floor: silence must reach true black so a black-starting music palette can turn the keyboard fully off
	                                             // (the 0.25 base scale in MusicColour keeps single-colour palettes visible at rest)
	constexpr DWORD REOPEN_CHECK_MS = 2000;      // default-device re-check cadence
}

bool AudioPulse::Start()
{
	if (m_running)
	{
		return true;
	}

	m_running = true;
	m_thread = std::thread(&AudioPulse::CaptureThread, this);
	return true;
}

void AudioPulse::Stop()
{
	if (!m_running)
	{
		return;
	}

	m_running = false;
	if (m_thread.joinable())
	{
		m_thread.join();
	}
}

void AudioPulse::CaptureThread()
{
	// COM apartment for the audio objects lives on this thread only.
	HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
	const bool comInitialised = SUCCEEDED(hr);

	while (m_running)
	{
		if (!m_audioClient && !OpenEndpoint())
		{
			// No device (yet) or another failure - back off and retry.
			m_level.store(MIN_LEVEL, std::memory_order_relaxed);
			for (DWORD waited = 0; m_running && waited < 1500; waited += 50)
			{
				Sleep(50);
			}
			continue;
		}

		// Track the default endpoint so device switches are picked up.
		const ULONGLONG loopStart = GetTickCount64();
		bool endpointChanged = false;

		while (m_running && !endpointChanged)
		{
			Sleep(8);

			// Periodically compare the default endpoint id.
			if (GetTickCount64() - loopStart >= REOPEN_CHECK_MS)
			{
				endpointChanged = true; // forces a cheap re-open check below
			}

			UINT32 packetFrames = 0;
			while (m_running && SUCCEEDED(m_captureClient->GetNextPacketSize(&packetFrames)) && packetFrames > 0)
			{
				BYTE* data = nullptr;
				UINT32 frames = 0;
				DWORD flags = 0;
				if (FAILED(m_captureClient->GetBuffer(&data, &frames, &flags, nullptr, nullptr)))
				{
					break;
				}

				const DWORD chunkMs = (frames * 1000u) / m_sampleRate;
				ProcessChunk((flags & AUDCLNT_BUFFERFLAGS_SILENT) == 0 ? data : nullptr, frames, chunkMs);

				m_captureClient->ReleaseBuffer(frames);
			}

			if (endpointChanged)
			{
				// Cheap identity check: reopen only if the default device id moved.
				std::wstring currentId;
				if (m_deviceEnumerator)
				{
					IMMDevice* device = nullptr;
					if (SUCCEEDED(m_deviceEnumerator->GetDefaultAudioEndpoint(eRender, eConsole, &device)) && device)
					{
						LPWSTR id = nullptr;
						if (SUCCEEDED(device->GetId(&id)) && id)
						{
							currentId = id;
							CoTaskMemFree(id);
						}
						device->Release();
					}
				}

				if (currentId != m_deviceId)
				{
					CloseEndpoint();
					break; // re-open on the next outer loop pass
				}

				endpointChanged = false; // same device; keep streaming
			}
		}

		CloseEndpoint();
	}

	if (comInitialised)
	{
		CoUninitialize();
	}
}

bool AudioPulse::OpenEndpoint()
{
	if (!m_deviceEnumerator)
	{
		if (FAILED(CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL,
			__uuidof(IMMDeviceEnumerator), reinterpret_cast<void**>(&m_deviceEnumerator))))
		{
			return false;
		}
	}

	IMMDevice* device = nullptr;
	if (FAILED(m_deviceEnumerator->GetDefaultAudioEndpoint(eRender, eConsole, &device)) || !device)
	{
		return false;
	}

	LPWSTR id = nullptr;
	if (SUCCEEDED(device->GetId(&id)) && id)
	{
		m_deviceId = id;
		CoTaskMemFree(id);
	}

	IAudioClient* client = nullptr;
	if (FAILED(device->Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr, reinterpret_cast<void**>(&client))) || !client)
	{
		device->Release();
		return false;
	}

	WAVEFORMATEX* mixFormat = nullptr;
	if (FAILED(client->GetMixFormat(&mixFormat)) || !mixFormat)
	{
		client->Release();
		device->Release();
		return false;
	}

	// Loopback capture on the render endpoint gives us whatever Windows plays.
	HRESULT hr = client->Initialize(AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_LOOPBACK,
		20 * 10000 /* 20 ms */, 0, mixFormat, nullptr);
	if (FAILED(hr))
	{
		CoTaskMemFree(mixFormat);
		client->Release();
		device->Release();
		return false;
	}

	m_channels = mixFormat->nChannels > 0 ? mixFormat->nChannels : 2;
	m_sampleRate = mixFormat->nSamplesPerSec > 0 ? mixFormat->nSamplesPerSec : 48000;

	// The loopback mix format is usually 32-bit float, but some endpoints give
	// 16-bit PCM - read the right sample type or we over-read the buffer.
	m_isFloat = mixFormat->wFormatTag == WAVE_FORMAT_IEEE_FLOAT;
	if (mixFormat->wFormatTag == WAVE_FORMAT_EXTENSIBLE)
	{
		const auto* extensible = reinterpret_cast<const WAVEFORMATEXTENSIBLE*>(mixFormat);
		m_isFloat = IsEqualGUID(extensible->SubFormat, KSDATAFORMAT_SUBTYPE_IEEE_FLOAT);
	}

	CoTaskMemFree(mixFormat);

	IAudioCaptureClient* capture = nullptr;
	if (FAILED(client->GetService(__uuidof(IAudioCaptureClient), reinterpret_cast<void**>(&capture))) || !capture)
	{
		client->Release();
		device->Release();
		return false;
	}

	if (FAILED(client->Start()))
	{
		capture->Release();
		client->Release();
		device->Release();
		return false;
	}

	m_audioClient = client;
	m_captureClient = capture;
	device->Release();
	return true;
}

void AudioPulse::CloseEndpoint()
{
	if (m_audioClient)
	{
		m_audioClient->Stop();
	}
	if (m_captureClient)
	{
		m_captureClient->Release();
		m_captureClient = nullptr;
	}
	if (m_audioClient)
	{
		m_audioClient->Release();
		m_audioClient = nullptr;
	}
}

// Band filter + RMS energy -> beat detection -> decaying envelope -> optional
// slew (smoothing) -> intensity scaling. Filter states and the rolling average
// persist across chunks; `data == nullptr` means an AUDCLNT_BUFFERFLAGS_SILENT
// packet (digital silence).
void AudioPulse::ProcessChunk(const BYTE* data, UINT32 frameCount, DWORD chunkMs)
{
	static float s_lowPassedBass = 0.0f;    // ~150 Hz low-pass state
	static float s_lowPassedMid = 0.0f;     // ~2 kHz low-pass state
	static float s_averageEnergy = 0.0f;    // rolling average of band energy
	static float s_lastLevelUpdate = 0.0f;

	const int channels = m_channels;
	const float rate = static_cast<float>(m_sampleRate);
	const float alphaBass = std::min(1.0f, 6.2831853f * BASS_LOW_PASS_HZ / rate);
	const float alphaMid = std::min(1.0f, 6.2831853f * MID_LOW_PASS_HZ / rate);
	const AudioBand band = m_band.load(std::memory_order_relaxed);

	double energySum = 0.0;
	UINT32 counted = 0;

	auto accumulate = [&](float mono)
	{
		s_lowPassedBass += alphaBass * (mono - s_lowPassedBass);
		s_lowPassedMid += alphaMid * (mono - s_lowPassedMid);

		float signal = 0.0f;
		switch (band)
		{
		case AudioBand::Bass:	signal = s_lowPassedBass; break;
		case AudioBand::Mid:	signal = s_lowPassedMid - s_lowPassedBass; break;
		case AudioBand::Treble:	signal = mono - s_lowPassedMid; break;
		case AudioBand::Full:	signal = mono; break;
		}

		energySum += static_cast<double>(signal) * signal;
		++counted;
	};

	if (data)
	{
		if (m_isFloat)
		{
			const float* samples = reinterpret_cast<const float*>(data);
			for (UINT32 frame = 0; frame < frameCount; ++frame)
			{
				float mono = 0.0f;
				for (int ch = 0; ch < channels; ++ch)
				{
					mono += samples[frame * channels + ch];
				}
				accumulate(mono / static_cast<float>(channels));
			}
		}
		else
		{
			const short* samples = reinterpret_cast<const short*>(data);
			for (UINT32 frame = 0; frame < frameCount; ++frame)
			{
				float mono = 0.0f;
				for (int ch = 0; ch < channels; ++ch)
				{
					mono += samples[frame * channels + ch] / 32768.0f;
				}
				accumulate(mono / static_cast<float>(channels));
			}
		}
	}
	else
	{
		counted = frameCount; // digital silence: zero energy
	}

	const float now = static_cast<float>(GetTickCount64());

	if (counted > 0)
	{
		const float energy = static_cast<float>(energySum / counted);

		// Adaptive rolling average so playback volume changes do not stick.
		s_averageEnergy = s_averageEnergy * 0.90f + energy * 0.10f;

		if (energy > s_averageEnergy * BEAT_THRESHOLD && energy > BEAT_FLOOR)
		{
			m_rawLevel.store(1.0f, std::memory_order_relaxed);
		}
	}

	// Exponential decay towards the calm floor.
	const float decayMs = m_decayMs.load(std::memory_order_relaxed);
	const float elapsed = std::min(200.0f, now - s_lastLevelUpdate);
	if (elapsed > 0.0f)
	{
		const float decayed = m_rawLevel.load(std::memory_order_relaxed) *
			std::pow(0.5f, elapsed / decayMs);
		m_rawLevel.store(std::max(MIN_LEVEL, decayed), std::memory_order_relaxed);
		s_lastLevelUpdate = now;
	}

	// Smoothing: slew the displayed envelope towards the raw one. 0 = follow
	// instantly, 1 = gently glide (about a dozen chunks for a full swing).
	const float smooth = m_smooth.load(std::memory_order_relaxed);
	const float slew = 1.0f - smooth * 0.92f;
	const float raw = m_rawLevel.load(std::memory_order_relaxed);
	const float current = m_level.load(std::memory_order_relaxed);
	const float moved = current + (raw - current) * slew;

	// Intensity scales the swing above the calm floor; floor stays visible.
	const float intensity = m_intensity.load(std::memory_order_relaxed);
	const float aboveFloor = std::min(1.0f, MIN_LEVEL + (moved - MIN_LEVEL) * intensity);
	m_level.store(std::max(MIN_LEVEL, aboveFloor), std::memory_order_relaxed);
}