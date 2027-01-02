#include "stdafx.h"
#include "HelperRun.h"
#include "Keyboard.h"
#include "Animations.h"
#include "ColourSync.h"
#include "AudioPulse.h"
#include "HardwareMonitor.h"
#include "FnEventSource.h"
#include "StockBlock.h"

namespace
{
	enum class Mode
	{
		Off,
		Static,
		Dynamic,
		Breathe,
		ColourBreathe,
		Transform,
		Blink,
		Music,
	};

	struct PaletteSet
	{
		std::vector<Colour> breathe;
		std::vector<Colour> colourBreathe;
		std::vector<Colour> transform;
		std::vector<Colour> blink;
		std::vector<Colour> music;
	};

	struct State
	{
		Mode mode = Mode::Static;
		Colour colour{ 0, 0, 255 };
		PaletteSet palettes;
		float speed = 1.0f;
		uint8_t brightness = 255;
		ColourSync::Source syncSource = ColourSync::Source::None;
		std::wstring syncSchedule;
		AudioBand audioBand = AudioBand::Bass;
		float audioIntensity = 1.0f;
		float audioSmooth = 0.5f;
		uint32_t generation = 0;
		bool exitRequested = false;
		// False when state.ini says Command=none: the GUI persisted a
		// non-lighting setting (fan/charge/profile/winlock/app prefs). Read the
		// file, refresh the runtime feed, but do NOT touch the keyboard —
		// re-applying the colour state used to flash both backlights.
		bool applyLighting = true;
	};

	std::wstring g_statePath;
	FILETIME g_lastSeenFileTime{};
	volatile bool g_stateDirty = false;
	volatile bool g_resumePending = false;

	// Tracks which master-enable / brightness values were already pushed to the EC
	// so unchanged values are not re-sent on every state change.
	bool g_appliedEnabled = false;
	uint8_t g_appliedBrightness = 0;
	bool g_appliedValid = false;

	// The colour actually pushed to the keyboard, mirrored into runtime.ini so the
	// GUI preview can follow every effect (music, animations, sync) in realtime.
	Colour g_runtimeColour{};
	bool g_runtimeEnabled = false;

	// Music pulse amplitude (0-255) at the time of the last runtime write; 255
	// outside music mode. Lets the GUI stream a real brightness pulse to the
	// external keyboard (the feed's static Brightness never pulses itself).
	uint8_t g_runtimeLevel = 255;

	// The brightness the keyboard is actually running at right now (the music
	// effect drops it to 0 for black frames - a black pulse means dark, not a
	// lit black). The feed reports this so the GUI preview and the VIA sync
	// show/truly mirror the dark state.
	uint8_t g_runtimeBrightness = 255;

	// Device-side EC brightness observed through the DCHU get export when it
	// differs from what we last wrote (-1 = none / channel unavailable). This is
	// how built-in Fn brightness shortcuts get mirrored into the GUI + VIA sync.
	int g_runtimeEcBrightness = -1;
	bool g_ecReadbackEnabled = false;

	// Which write path is live: "insyde" (hardware), "fake" (CLEVO_KB_FAKE test
	// mode) or "none" (InsydeDCHU.dll missing - every write no-ops silently).
	const wchar_t* g_deviceName = L"none";

	std::wstring StateDirectory()
	{
		wchar_t localAppData[MAX_PATH] = {};
		const DWORD len = GetEnvironmentVariableW(L"LOCALAPPDATA", localAppData, MAX_PATH);
		if (len == 0 || len >= MAX_PATH)
		{
			return L".";
		}

		return std::wstring(localAppData) + L"\\ClevoKb";
	}

	std::wstring Trim(const std::wstring& value)
	{
		const auto first = value.find_first_not_of(L" \t\r\n");
		if (first == std::wstring::npos)
		{
			return {};
		}

		const auto last = value.find_last_not_of(L" \t\r\n");
		return value.substr(first, last - first + 1);
	}

	std::wstring ToLower(std::wstring value)
	{
		std::transform(value.begin(), value.end(), value.begin(), ::towlower);
		return value;
	}

	std::wstring ReadIni(const wchar_t* section, const wchar_t* key, const wchar_t* fallback)
	{
		wchar_t buffer[2048] = {};
		const DWORD len = GetPrivateProfileStringW(section, key, fallback, buffer, 2048, g_statePath.c_str());
		return std::wstring(buffer, len);
	}

	bool ParseColourToken(const std::wstring& token, Colour& out)
	{
		if (token.size() != 6)
		{
			return false;
		}

		wchar_t* end = nullptr;
		const unsigned long raw = std::wcstoul(token.c_str(), &end, 16);
		if (end != token.c_str() + token.size())
		{
			return false;
		}

		out[INDEX_COLOUR_RED] = static_cast<uint8_t>((raw >> 16) & 0xFF);
		out[INDEX_COLOUR_GREEN] = static_cast<uint8_t>((raw >> 8) & 0xFF);
		out[INDEX_COLOUR_BLUE] = static_cast<uint8_t>(raw & 0xFF);
		return true;
	}

	std::vector<Colour> ParseColourList(const std::wstring& csv)
	{
		std::vector<Colour> colours{};

		size_t start = 0;
		while (start <= csv.size())
		{
			const size_t comma = csv.find(L',', start);
			const std::wstring token = Trim(csv.substr(start,
				comma == std::wstring::npos ? std::wstring::npos : comma - start));

			Colour colour{};
			if (!token.empty() && ParseColourToken(token, colour))
			{
				colours.push_back(colour);
			}

			if (comma == std::wstring::npos)
			{
				break;
			}

			start = comma + 1;
		}

		return colours;
	}

	Mode ParseMode(const std::wstring& mode)
	{
		if (mode == L"off")				return Mode::Off;
		if (mode == L"dynamic")			return Mode::Dynamic;
		if (mode == L"breathe")			return Mode::Breathe;
		if (mode == L"colorbreathe")	return Mode::ColourBreathe;
		if (mode == L"transform")		return Mode::Transform;
		if (mode == L"blink")			return Mode::Blink;
		if (mode == L"music")			return Mode::Music;

		return Mode::Static;
	}

	const wchar_t* ModeName(Mode mode)
	{
		switch (mode)
		{
		case Mode::Off:				return L"off";
		case Mode::Dynamic:			return L"dynamic";
		case Mode::Breathe:			return L"breathe";
		case Mode::ColourBreathe:	return L"colorbreathe";
		case Mode::Transform:		return L"transform";
		case Mode::Blink:			return L"blink";
		case Mode::Music:			return L"music";
		default:					return L"static";
		}
	}

	const std::vector<Colour>& PaletteFor(const State& state)
	{
		switch (state.mode)
		{
		case Mode::Breathe:			return state.palettes.breathe;
		case Mode::ColourBreathe:	return state.palettes.colourBreathe;
		case Mode::Transform:		return state.palettes.transform;
		case Mode::Blink:			return state.palettes.blink;
		case Mode::Music:			return state.palettes.music;
		default:					static const std::vector<Colour> empty{}; return empty;
		}
	}

	// Rebuild animation only when its inputs actually changed, so unrelated edits
	// (e.g. a brightness tweak) do not restart a running effect.
	std::wstring AnimationSignature(const State& state)
	{
		std::wstring signature = std::to_wstring(static_cast<int>(state.mode));
		signature += L"|" + std::to_wstring(std::lround(state.speed * 100.0f));

		for (const auto& colour : PaletteFor(state))
		{
			wchar_t hex[8] = {};
			swprintf_s(hex, L"%02X%02X%02X", colour[INDEX_COLOUR_RED], colour[INDEX_COLOUR_GREEN], colour[INDEX_COLOUR_BLUE]);
			signature += L"|" + std::wstring(hex);
		}

		return signature;
	}

	std::unique_ptr<IAnimation> CreateAnimation(const State& state)
	{
		switch (state.mode)
		{
		case Mode::Breathe:			return std::make_unique<BreatheAnimation>(state.palettes.breathe, state.speed);
		case Mode::ColourBreathe:	return std::make_unique<BreatheAnimationNewColours>(state.palettes.colourBreathe, state.speed);
		case Mode::Transform:		return std::make_unique<ColourTransformAnimation>(state.palettes.transform, state.speed);
		case Mode::Blink:			return std::make_unique<PulsatingBlinkAnimation>(state.palettes.blink, state.speed);
		default:					return nullptr;
		}
	}

	void RefreshFileStamp()
	{
		WIN32_FILE_ATTRIBUTE_DATA attributes{};
		if (GetFileAttributesExW(g_statePath.c_str(), GetFileExInfoStandard, &attributes))
		{
			g_lastSeenFileTime = attributes.ftLastWriteTime;
		}
	}

	bool PeekFileChanged()
	{
		WIN32_FILE_ATTRIBUTE_DATA attributes{};
		if (!GetFileAttributesExW(g_statePath.c_str(), GetFileExInfoStandard, &attributes))
		{
			return false;
		}

		return CompareFileTime(&attributes.ftLastWriteTime, &g_lastSeenFileTime) != 0;
	}

	bool ReadState(State& state)
	{
		RefreshFileStamp();

		if (GetFileAttributesW(g_statePath.c_str()) == INVALID_FILE_ATTRIBUTES)
		{
			return false;
		}

		state.generation = GetPrivateProfileIntW(L"Control", L"Generation", state.generation, g_statePath.c_str());

		state.mode = ParseMode(ToLower(Trim(ReadIni(L"State", L"Mode", L"static"))));

		Colour colour{};
		if (!ParseColourToken(ToLower(Trim(ReadIni(L"State", L"Color", L"0000FF"))), colour))
		{
			colour = Colour{ 0, 0, 255 };
		}
		state.colour = colour;

		const float speed = static_cast<float>(_wtof(Trim(ReadIni(L"State", L"Speed", L"1")).c_str()));
		state.speed = std::min(4.0f, std::max(0.25f, speed > 0.0f ? speed : 1.0f));

		const int brightness = GetPrivateProfileIntW(L"State", L"Brightness", 255, g_statePath.c_str());
		state.brightness = static_cast<uint8_t>(std::min(255, std::max(0, brightness)));

		state.palettes.breathe = ParseColourList(ReadIni(L"Palette_Breathe", L"Colors", L""));
		state.palettes.colourBreathe = ParseColourList(ReadIni(L"Palette_ColourBreathe", L"Colors", L""));
		state.palettes.transform = ParseColourList(ReadIni(L"Palette_Transform", L"Colors", L""));
		state.palettes.blink = ParseColourList(ReadIni(L"Palette_Blink", L"Colors", L""));
		state.palettes.music = ParseColourList(ReadIni(L"Palette_Music", L"Colors", L""));

		state.syncSource = ColourSync::ParseSource(Trim(ReadIni(L"StaticSync", L"Source", L"none")));
		state.syncSchedule = Trim(ReadIni(L"StaticSync", L"Schedule", L""));

		state.audioBand = AudioPulse::ParseBand(Trim(ReadIni(L"Audio", L"Band", L"bass")));
		const float intensity = static_cast<float>(_wtof(Trim(ReadIni(L"Audio", L"Intensity", L"1")).c_str()));
		state.audioIntensity = std::min(2.0f, std::max(0.25f, intensity > 0.0f ? intensity : 1.0f));
		const float smooth = static_cast<float>(_wtof(Trim(ReadIni(L"Audio", L"Smooth", L"0.5")).c_str()));
		state.audioSmooth = std::min(1.0f, std::max(0.0f, smooth >= 0.0f && smooth <= 1.0f ? smooth : 0.5f));

		state.exitRequested = _wcsicmp(Trim(ReadIni(L"Control", L"Command", L"apply")).c_str(), L"exit") == 0;
		state.applyLighting = _wcsicmp(Trim(ReadIni(L"Control", L"Command", L"apply")).c_str(), L"none") != 0;
		return true;
	}

	// Palette[0] is the calm colour, palette[last] the peak one; a single colour
	// pulses in brightness instead.
	Colour MusicColour(const State& state, float level)
	{
		const auto& palette = state.palettes.music;
		if (palette.empty())
		{
			return Colour{ 0, 0, 255 };
		}

		if (palette.size() == 1)
		{
			const float scale = 0.25f + 0.75f * std::min(1.0f, std::max(0.0f, level));
			Colour scaled{};
			for (size_t channel = 0; channel < 3; ++channel)
			{
				scaled[channel] = static_cast<uint8_t>(palette[0][channel] * scale);
			}
			return scaled;
		}

		const float clamped = std::min(1.0f, std::max(0.0f, level));
		const float position = clamped * static_cast<float>(palette.size() - 1);
		const size_t index = std::min(palette.size() - 2, static_cast<size_t>(position));
		const float t = position - static_cast<float>(index);

		Colour blended{};
		for (size_t channel = 0; channel < 3; ++channel)
		{
			const auto value = palette[index][channel] + (palette[index + 1][channel] - palette[index][channel]) * t;
			blended[channel] = static_cast<uint8_t>(std::lround(value));
		}
		return blended;
	}

	// Fixed-content snapshot of the live output; the GUI polls it at ~30 fps and
	// falls back to its own state when the tick goes stale (helper not running).
	void WriteRuntime(const State& state)
	{
		char buffer[288] = {};
		const int length = sprintf_s(buffer,
			"[Runtime]\r\nColor=%02X%02X%02X\r\nBrightness=%u\r\nEnabled=%u\r\nMode=%ls\r\nDevice=%ls\r\nTick=%llu\r\nLevel=%u\r\nEcBrightness=%d\r\n",
			g_runtimeColour[INDEX_COLOUR_RED], g_runtimeColour[INDEX_COLOUR_GREEN],
			g_runtimeColour[INDEX_COLOUR_BLUE], static_cast<unsigned>(g_runtimeBrightness),
			g_runtimeEnabled ? 1u : 0u, ModeName(state.mode), g_deviceName,
			static_cast<unsigned long long>(GetTickCount64()),
			static_cast<unsigned>(g_runtimeLevel), g_runtimeEcBrightness);

		HANDLE file = CreateFileW((StateDirectory() + L"\\runtime.ini").c_str(),
			GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_ALWAYS,
			FILE_ATTRIBUTE_TEMPORARY, nullptr);
		if (IS_HANDLE_VALID(file))
		{
			DWORD written = 0;
			WriteFile(file, buffer, static_cast<DWORD>(length), &written, nullptr);
			CloseHandle(file);
		}
	}

	void ApplyState(Keyboard& keyboard, const State& state, ColourSync& colourSync, AudioPulse& audioPulse,
		std::unique_ptr<IAnimation>& animation, std::wstring& signature, size_t& frameIndex, bool force = false)
	{
		if (state.mode == Mode::Off)
		{
			if (force || !g_appliedValid || g_appliedEnabled)
			{
				keyboard.SetEnabled(false);
				g_appliedEnabled = false;
			}

			// Some firmwares ignore the master switch, so also drive the
			// brightness path to dark; either command turning the LEDs off is
			// enough, and leaving Off restores the real brightness value.
			if (force || !g_appliedValid || g_appliedBrightness != 0)
			{
				keyboard.SetBrightness(0);
				g_appliedBrightness = 0;
			}

			g_runtimeColour = Colour{ 0, 0, 0 };
			g_runtimeEnabled = false;
			g_runtimeLevel = 255;
			g_runtimeBrightness = 0;
			WriteRuntime(state);

			animation.reset();
			signature.clear();
			g_appliedValid = true;
			return;
		}

		if (force || !g_appliedValid || !g_appliedEnabled)
		{
			keyboard.SetEnabled(true);
			g_appliedEnabled = true;
		}

		if (force || !g_appliedValid || g_appliedBrightness != state.brightness)
		{
			keyboard.SetBrightness(state.brightness);
			g_appliedBrightness = state.brightness;
		}

		g_appliedValid = true;
		g_runtimeEnabled = true;
		g_runtimeLevel = 255;
		g_runtimeBrightness = state.brightness;

		if (state.mode == Mode::Music)
		{
			audioPulse.SetDecay(350.0f / state.speed);
			audioPulse.SetBand(state.audioBand);
			audioPulse.SetIntensity(state.audioIntensity);
			audioPulse.SetSmooth(state.audioSmooth);
		}

		if (state.mode == Mode::Static || state.mode == Mode::Dynamic)
		{
			// Dynamic is the time-of-day schedule promoted to its own effect.
			const ColourSync::Source source = state.mode == Mode::Dynamic
				? ColourSync::Source::Schedule
				: state.syncSource;

			colourSync.Configure(source, state.syncSchedule);

			Colour target = state.colour;
			if (source != ColourSync::Source::None && colourSync.Compute(target))
			{
				g_runtimeColour = target;
				keyboard.SetColour(target[INDEX_COLOUR_RED],
					target[INDEX_COLOUR_GREEN],
					target[INDEX_COLOUR_BLUE], Zone::ALL);
			}
			else
			{
				g_runtimeColour = state.colour;
				keyboard.SetColour(state.colour[INDEX_COLOUR_RED],
					state.colour[INDEX_COLOUR_GREEN],
					state.colour[INDEX_COLOUR_BLUE], Zone::ALL);
			}

			WriteRuntime(state);
			animation.reset();
			signature.clear();
			return;
		}

		const std::wstring newSignature = AnimationSignature(state);
		if (force || !animation || newSignature != signature)
		{
			animation = CreateAnimation(state);
			frameIndex = 0;
			signature = newSignature;
		}

		WriteRuntime(state);
	}

	// Fn-key setbacklight applied in Hardware::Monitor on the command thread:
	// adopt the EC duty into the helper's applied-brightness tracking and
	// mirror the state into state.ini [State] Brightness/Mode (Command=none so
	// the state loop does not re-send lighting / the mode package). Off keeps
	// the current level's duty as the slider value so toggling back on (from
	// the Fn key or the app) restores the same level.
	void ApplyBacklightState(State& state, bool on, uint8_t duty, int level, uint8_t levelDuty)
	{
		g_appliedValid = true;
		g_appliedBrightness = duty;
		g_runtimeBrightness = duty;
		g_runtimeEnabled = on;
		g_runtimeEcBrightness = -1;

		const std::wstring currentMode = ToLower(Trim(ReadIni(L"State", L"Mode", L"static")));
		const std::wstring lastMode = Trim(ReadIni(L"Gui", L"LastMode", L"static"));
		const std::wstring restoreMode = (lastMode.empty() || ToLower(lastMode) == L"off") ? L"static" : lastMode;
		const std::wstring mode = on
			? (currentMode == L"off" ? restoreMode : currentMode)
			: std::wstring(L"off");

		if (!on && currentMode != L"off")
		{
			WritePrivateProfileStringW(L"Gui", L"LastMode", currentMode.c_str(), g_statePath.c_str());
		}

		const std::wstring brightness = std::to_wstring(static_cast<int>(levelDuty));
		WritePrivateProfileStringW(L"State", L"Mode", mode.c_str(), g_statePath.c_str());
		WritePrivateProfileStringW(L"State", L"Brightness", brightness.c_str(), g_statePath.c_str());
		WritePrivateProfileStringW(L"Control", L"Command", L"none", g_statePath.c_str());

		state.mode = ParseMode(ToLower(mode));
		state.brightness = levelDuty;
		state.applyLighting = false;
		RefreshFileStamp();
		WriteRuntime(state);
		(void)level;
	}

	void PumpMessages()
	{
		MSG message{};
		while (PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE))
		{
			TranslateMessage(&message);
			DispatchMessageW(&message);
		}
	}

	// Sleeps in short slices so state-file changes and power-resume events are
	// noticed promptly instead of blocking for a whole animation frame.
	void SleepSliced(uint32_t totalMs)
	{
		uint32_t remaining = totalMs;

		while (remaining > 0)
		{
			PumpMessages();

			if (PeekFileChanged())
			{
				g_stateDirty = true;
				return;
			}

			const uint32_t slice = std::min<uint32_t>(remaining, 50);
			Sleep(slice);
			remaining -= slice;
		}
	}

	LRESULT CALLBACK HelperWindowProc(HWND window, UINT message, WPARAM wParam, LPARAM lParam)
	{
		if (message == WM_POWERBROADCAST &&
			(wParam == PBT_APMRESUMEAUTOMATIC || wParam == PBT_APMRESUMESUSPEND))
		{
			g_resumePending = true;
			return TRUE;
		}

		return DefWindowProcW(window, message, wParam, lParam);
	}

	HWND CreatePowerMessageWindow(HINSTANCE instance)
	{
		WNDCLASSEXW windowClass{};
		windowClass.cbSize = sizeof(windowClass);
		windowClass.lpfnWndProc = HelperWindowProc;
		windowClass.hInstance = instance;
		windowClass.lpszClassName = L"ClevoKbHelperWindow";

		RegisterClassExW(&windowClass);

		return CreateWindowExW(0, windowClass.lpszClassName, L"ClevoKbHelper",
			0, 0, 0, 0, 0, HWND_MESSAGE, nullptr, instance, nullptr);
	}

	void WritePidFile()
	{
		const std::wstring pidPath = StateDirectory() + L"\\helper.pid";
		HANDLE file = CreateFileW(pidPath.c_str(), GENERIC_WRITE, 0, nullptr,
			CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
		if (IS_HANDLE_VALID(file))
		{
			char pid[16] = {};
			const int length = sprintf_s(pid, "%lu", GetCurrentProcessId());
			DWORD written = 0;
			WriteFile(file, pid, length, &written, nullptr);
			CloseHandle(file);
		}
	}

	void DeletePidFile()
	{
		DeleteFileW((StateDirectory() + L"\\helper.pid").c_str());
	}

	void RunLoop(Keyboard& keyboard, const HWND powerWindow, State& state)
	{
		std::unique_ptr<IAnimation> animation{};
		std::wstring signature{};
		size_t frameIndex = 0;

		ColourSync colourSync;
		AudioPulse audioPulse;
		bool audioRunning = false;

	// Static-mode sync bookkeeping.
	ULONGLONG lastSyncCheck = 0;
	Colour lastSyncColour{};

	// Built-in Fn brightness detection bookkeeping.
	ULONGLONG lastEcPoll = 0;
	bool loggedGetProbe = false;

		ApplyState(keyboard, state, colourSync, audioPulse, animation, signature, frameIndex, true);
		if (state.mode == Mode::Music)
		{
			audioPulse.SetDecay(350.0f / state.speed);
			audioPulse.Start();
			audioRunning = true;
		}

		bool running = true;
		while (running)
		{
			PumpMessages();

			// Hardware telemetry + fan-curve + command polling; self-throttles
			// to ~1 Hz internally so every call site can afford it.
			Hardware::Monitor::Instance().Tick();

			// Standalone Fn engine: 2 s ownership poll + Owned notify loop.
			FnEventSource::Instance().Tick();

			// Stash full block: 250 ms watchdog while oem-stash.json exists.
			StockBlock::Tick();

			if (g_resumePending)
			{
				// The EC forgets its state over sleep; push everything again.
				g_resumePending = false;
				ApplyState(keyboard, state, colourSync, audioPulse, animation, signature, frameIndex, true);
				printf("[ClevoKb] resumed from sleep, state re-applied\n");
			}

			if (g_stateDirty || PeekFileChanged())
			{
				g_stateDirty = false;
				ReadState(state);

				if (state.exitRequested)
				{
					running = false;
					break;
				}

				if (state.applyLighting)
				{
					ApplyState(keyboard, state, colourSync, audioPulse, animation, signature, frameIndex);
					printf("[ClevoKb] state applied (generation %lu)\n", state.generation);
					fflush(stdout);
				}
				else
				{
					// Command=none: a non-lighting setting changed (fan mode,
					// charge mode, profile, winlock, app prefs). Refresh the
					// runtime feed so the GUI preview/sync stays fresh, but do
					// not re-send the colour state — that flashed the keyboard.
					WriteRuntime(state);
					printf("[ClevoKb] state read (generation %lu, lighting untouched)\n", state.generation);
					fflush(stdout);
				}
			}

			// The EC accepts brightness writes from outside this helper (built-in
			// Fn shortcuts). Poll the brightness block through the DCHU get export
			// once per second and surface device-side changes to the GUI via the
			// runtime feed; the channel self-disables unless a read reproduces a
			// value we wrote (the export's semantics are undocumented).
			if (wcscmp(g_deviceName, L"insyde") == 0 && GetTickCount64() - lastEcPoll >= 1000)
			{
				lastEcPoll = GetTickCount64();
				uint8_t raw = 0;
				if (!g_ecReadbackEnabled)
				{
					if (g_appliedValid && g_appliedBrightness > 0 && keyboard.TryReadBrightness(raw))
					{
						if (!loggedGetProbe)
						{
							loggedGetProbe = true;
							printf("[ClevoKb] EC readback probe: raw=%u applied=%u result=%lu flag=0x%02X\n",
								raw, g_appliedBrightness, keyboard.LastGetResult(), keyboard.LastGetFlag());
						}

						if (raw == g_appliedBrightness)
						{
							g_ecReadbackEnabled = true;
							printf("[ClevoKb] EC brightness readback enabled\n");
						}
					}
				}
				else if (keyboard.TryReadBrightness(raw))
				{
					if (raw != g_appliedBrightness)
					{
						// Device-side change (Fn key): publish it; the GUI mirrors it
						// into state.ini and the VIA sync pushes it to the external
						// keyboard. ApplyState adopts the value without rewriting.
						g_runtimeEcBrightness = raw;
						WriteRuntime(state);
					}
					else if (g_runtimeEcBrightness != -1)
					{
						g_runtimeEcBrightness = -1;
						WriteRuntime(state);
					}
				}
			}

			if (state.mode == Mode::Music)
			{
				if (!audioRunning)
				{
					audioPulse.SetDecay(350.0f / state.speed);
					audioPulse.Start();
					audioRunning = true;
				}

				const float pulseLevel = std::min(1.0f, std::max(0.0f, audioPulse.Level()));
				g_runtimeLevel = static_cast<uint8_t>(std::lround(pulseLevel * 255.0f));
				Colour colour = MusicColour(state, audioPulse.Level());

				// A near-black pulse frame (a palette that starts at black during
				// silence blends to a few percent of the peak colour) means dark:
				// snap to true black so the keyboard is actually off, not lit with
				// a dim "mid" colour.
				if (std::max({ colour[0], colour[1], colour[2] }) <= 12)
				{
					colour = Colour{ 0, 0, 0 };
				}
				g_runtimeColour = colour;

				// Smooth silence fade: palettes that start (near) black ramp the EC
				// brightness down with the envelope (smoothstep over the last 15% of
				// level) instead of stepping from "dim colour at full brightness"
				// straight to off. Palettes with a visible base colour keep their
				// dim-at-rest look at full brightness.
				bool blackStart = false;
				if (!state.palettes.music.empty())
				{
					const auto& head = state.palettes.music.front();
					blackStart = std::max({ head[0], head[1], head[2] }) <= 12;
				}

				float fade = 1.0f;
				if (blackStart)
				{
					const float t = std::min(1.0f, pulseLevel / 0.15f);
					fade = t * t * (3.0f - 2.0f * t);
				}

				// A black pulse frame means truly dark (brightness 0 lights nothing);
				// g_appliedBrightness tracks the last written value so each
				// transition writes at most once.
				const bool black = colour[0] == 0 && colour[1] == 0 && colour[2] == 0;
				const uint8_t targetBrightness = black
					? 0u
					: static_cast<uint8_t>(std::lround(state.brightness * fade));
				if (g_appliedBrightness != targetBrightness)
				{
					keyboard.SetBrightness(targetBrightness);
					g_appliedBrightness = targetBrightness;
				}

				g_runtimeBrightness = targetBrightness;
				keyboard.SetColour(colour[INDEX_COLOUR_RED],
					colour[INDEX_COLOUR_GREEN],
					colour[INDEX_COLOUR_BLUE], Zone::ALL);
				WriteRuntime(state);

				SleepSliced(20);
				continue;
			}

			if (audioRunning)
			{
				audioPulse.Stop();
				audioRunning = false;
			}

			if (animation)
			{
				if (frameIndex >= animation->Size())
				{
					frameIndex = 0;
				}

				uint32_t frameTimeMs = 50;
				if (const auto frame = animation->GetFrame(static_cast<uint32_t>(frameIndex)))
				{
					g_runtimeColour = frame->colour;
					keyboard.SetColour(
						frame->colour[INDEX_COLOUR_RED],
						frame->colour[INDEX_COLOUR_GREEN],
						frame->colour[INDEX_COLOUR_BLUE],
						frame->zone);
					WriteRuntime(state);

					frameTimeMs = frame->ms_time;
				}

				SleepSliced(frameTimeMs);
				++frameIndex;
				continue;
			}

			// No animation (off/static/hardware-less idle): keep polling fast and,
			// for static sync and the dynamic schedule, refresh every 2 seconds.
			const bool syncActive = state.mode == Mode::Dynamic ||
				(state.mode == Mode::Static && state.syncSource != ColourSync::Source::None);
			if (syncActive && GetTickCount64() - lastSyncCheck >= 2000)
			{
				lastSyncCheck = GetTickCount64();

				Colour target{};
				if (colourSync.Compute(target) &&
					(target[0] != lastSyncColour[0] ||
					 target[1] != lastSyncColour[1] ||
					 target[2] != lastSyncColour[2]))
				{
					lastSyncColour = target;
					g_runtimeColour = target;
					keyboard.SetColour(target[INDEX_COLOUR_RED],
						target[INDEX_COLOUR_GREEN],
						target[INDEX_COLOUR_BLUE], Zone::ALL);
					WriteRuntime(state);
				}
			}

			SleepSliced(50);
		}

		if (audioRunning)
		{
			audioPulse.Stop();
		}

		std::ignore = powerWindow;
	}
}

int HelperRun::Main()
{
	// A scheduled-task spawn owns its console window and would otherwise show a
	// black console on the desktop at every logon. Hide it when this process is
	// the ONLY one attached (a manually-run helper shares the caller's terminal,
	// which must stay visible). Output goes to the ClevoKb log files regardless.
	HWND consoleWindow = GetConsoleWindow();
	if (consoleWindow != nullptr)
	{
		DWORD consoleProcesses[8] = {};
		const int attached = GetConsoleProcessList(consoleProcesses, 8);
		if (attached == 1)
		{
			ShowWindow(consoleWindow, SW_HIDE);
		}
	}

	// Single-instance guard; a second helper exits immediately.
	HANDLE mutex = CreateMutexW(nullptr, TRUE, L"Local\\ClevoKbHelperMutex");
	if (!IS_HANDLE_VALID(mutex))
	{
		return 1;
	}

	if (GetLastError() == ERROR_ALREADY_EXISTS)
	{
		CloseHandle(mutex);
		return 0;
	}

	CreateDirectoryW(StateDirectory().c_str(), nullptr);
	g_statePath = StateDirectory() + L"\\state.ini";

	State state{};
	if (!ReadState(state))
	{
		// No state yet - show a neutral static colour until the GUI writes one.
		RefreshFileStamp();
	}

	// A stale Command=exit (left by a crash or an external cleanup script) must
	// never kill a fresh spawn; exits are only honoured when the state file
	// changes while this helper is running.
	state.exitRequested = false;

	Keyboard keyboard;

	// Make the write path observable: a missing InsydeDCHU.dll used to silence
	// every keyboard write with no trace anywhere.
	const bool fakeMode = GetEnvironmentVariableW(L"CLEVO_KB_FAKE", nullptr, 0) != 0;
	g_deviceName = fakeMode ? L"fake" : (keyboard.IsWriteReady() ? L"insyde" : L"none");

	WritePidFile();

	printf("[ClevoKb] helper running (pid %lu, fake=%d)\n", GetCurrentProcessId(),
		fakeMode ? 1 : 0);

	Hardware::Monitor::Instance().Start();

	// Standalone Fn engine wiring: setbacklight applies through the existing
	// Keyboard object and syncs the applied-brightness tracking + state.ini.
	Hardware::Monitor::Instance().SetKeyboard(&keyboard);
	Hardware::Monitor::Instance().SetBacklightAppliedCallback(
		[&state](bool on, uint8_t duty, int level, uint8_t levelDuty)
		{
			ApplyBacklightState(state, on, duty, level, levelDuty);
		});
	FnEventSource::Instance().Start();
	StockBlock::Start();

	HWND powerWindow = CreatePowerMessageWindow(GetModuleHandleW(nullptr));

	RunLoop(keyboard, powerWindow, state);

	StockBlock::Stop();
	FnEventSource::Instance().Stop();
	Hardware::Monitor::Instance().Shutdown();

	printf("[ClevoKb] helper stopped\n");

	DeletePidFile();
	CloseHandle(mutex);
	return 0;
}

int HelperRun::InjectTestEvent(unsigned long value)
{
	// DEBUG ONLY: write %LOCALAPPDATA%\ClevoKb\fn-sim.ini; the running helper's
	// FnEventSource picks it up and publishes the value to the pipe/log without
	// touching the AcpiBridge device or OutLog. Kept out of hardware-cmd.ini so
	// the app's command generations and acks are never disturbed.
	const std::wstring directory = StateDirectory();
	CreateDirectoryW(directory.c_str(), nullptr);
	const std::wstring simPath = directory + L"\\fn-sim.ini";
	char body[128] = {};
	const int length = sprintf_s(body, "[Sim]\r\nSeq=%llu\r\nValue=%lu\r\n",
		static_cast<unsigned long long>(GetTickCount64()), value);
	HANDLE file = CreateFileW(simPath.c_str(), GENERIC_WRITE,
		FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, CREATE_ALWAYS,
		FILE_ATTRIBUTE_NORMAL, nullptr);
	if (IS_HANDLE_VALID(file))
	{
		DWORD written = 0;
		WriteFile(file, body, static_cast<DWORD>(length), &written, nullptr);
		CloseHandle(file);
		printf("[ClevoKb] fnsim queued value=%lu (debug-only test injection)\n", value);
		return 0;
	}

	printf("[ClevoKb] fnsim failed to write %ls\n", simPath.c_str());
	return 1;
}