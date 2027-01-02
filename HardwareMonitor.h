// Hardware control surface for the Clevo ODM WMI interface (CLEVO_GET,
// GUID ABBC0F6D-8EA1-11D1-00A0-C90629100000). Everything here was verified
// live on this machine (2026-11-16) and cross-checked against Clevo Control
// Center's own DCHUService/ControlGPU code (payload encodings match).
//
// The helper must run elevated for these calls (WmiAcpi denies method
// invocation to non-admin callers). When unelevated the module reports
// Device=wmi-denied and the GUI shows the "enable Run at startup" hint.
//
// Files (mirrors the keyboard's state.ini / runtime.ini pattern):
//   hardware-cmd.ini  - GUI -> helper: [Command] Generation/Action/args,
//                       [FanCurve] configuration. Never written by the helper.
//   hardware.ini      - helper -> GUI: [Hardware] telemetry snapshot +
//                       [Ack] last executed command generation.
#pragma once

#include "stdafx.h"
#include "WbemService.h"
#include <functional>

class Keyboard;

namespace Hardware
{
	// Shared hardware.log writer (same line format as Monitor::HwLog).
	void LogLine(const wchar_t* text);

	struct Snapshot
	{
		bool valid = false;        // WMI reachable and reads succeeded
		bool elevated = false;     // helper token has administrator rights
		uint32_t fan1Duty = 0;     // raw EC duty 0-255 (fan1 = CPU)
		int fan1Temp = -1;         // degrees C (fan info byte 2)
		uint32_t fan2Duty = 0;     // fan2 = GPU
		int fan2Temp = -1;
		uint32_t rpm1 = 0;         // calibrated fan RPM from DCHU 12 (CC40 formula), 0 when unavailable
		uint32_t rpm2 = 0;
		int profile = -1;          // AppSettings page 1 offset 1 (0-4, -1 unknown)
		int chargeStatus = -1;     // Flexicharger enabled bit
		int chargeStart = -1;      // start %
		int chargeEnd = -1;        // stop %
		int gc6Flag = -1;          // EnableCoprocPowerControl bit 0x40 (-1 unknown)
		int fanOffset = -1;        // EC fan-offset percent (AppSettings 4,7; -1 unknown)
		int ecFanMode = -1;        // EC fan-mode byte readback (AppSettings 4,5: 0 auto / 1 max / 6 custom / 9 IQST; -1 unknown)
		int fnLock = -1;           // EC AppSettings(1,36) Fn-key Lock: 1=on 2=off -> 0/1 (-1 unknown)
		int winKeyLock = -1;       // EC AppSettings(1,37) Win key lock: 2=on 1=off -> 0/1 (-1 unknown)
		int swapWinFn = -1;        // EC AppSettings(1,38) Swap Win-Fn: 1=on 2=off -> 0/1 (-1 unknown)
		int touchpad = -1;         // EC AppSettings(1,10) == 1 (-1 unknown)
		int camera = -1;           // EC AppSettings(1,6) != 0 (-1 unknown)
		int airplane = -1;         // HKLM RadioManagement\SystemRadioState 0/1 (-1 unknown)
		int overrideBootEffect = -1; // EC AppSettings(2,7) Override Boot Effect 0/1 (-1 unknown)
		int sleepTimerEnabled = -1;  // EC AppSettings(2,36) Keyboard Sleep timer status 0/1 (-1 unknown)
		int sleepTimerSeconds = -1;  // EC AppSettings(2,37) H/M/S seconds, <5 reads as 30 like CC40 (-1 unknown)
		int bootEffectSupported = -1; // DCHU 13 byte 43 bit 0: Override Boot Effect supported 0/1 (-1 unknown)
		int flexikeyKb = -1;       // EC AppSettings(1,8) Flexikey keyboard enable 0/1 (-1 unknown)
		int flexikeyMouse = -1;    // EC AppSettings(1,9) Flexikey mouse enable 0/1 (-1 unknown)
		int backlightStatus = -1;  // EC AppSettings(2,80) backlight status 0/1 (-1 unknown)
		int backlightLevel = -1;   // EC AppSettings(2,35) backlight level 1..4 (-1 unknown)
		int backlightDuty = -1;    // stock duty for status/level (47/95/143/191; 0 when off; -1 unknown)
		uint64_t tick = 0;
	};

	class Monitor
	{
	public:
		static Monitor& Instance();

		// One-time init: COM/WMI connect, DLL export probe, first poll.
		void Start();

		// Called from the helper main loop every slice; self-throttles the
		// 1-second poll and processes GUI commands when the file changes.
		void Tick();

		void Shutdown();

		// Fn-key backlight action (setbacklight): applies through the helper's
		// existing Keyboard object (DCHU 103/244) on the command thread.
		void SetKeyboard(Keyboard* keyboard) { m_keyboard = keyboard; }
		void SetBacklightAppliedCallback(std::function<void(bool on, uint8_t duty, int level, uint8_t levelDuty)> callback)
		{
			m_backlightApplied = std::move(callback);
		}

	private:
		Monitor() = default;

		bool EnsureWmi();
		void Poll();
		void HandleCommands();
		void RunCurve();
		void MaintainMaxFan();
		void WriteTelemetry(const wchar_t* ackDetail);
		uint32_t ExecGet(const wchar_t* method, bool& ok);
		uint32_t ExecSetU32(const wchar_t* method, uint32_t data, bool& ok);
		uint32_t ExecSetU64(const wchar_t* method, unsigned long long data, bool& ok);
		void FindNvidiaKey();
		bool ReadGc6Flag(int& value);
		bool WriteGc6Flag(bool enabled);
		bool EnsureGpuTool();
		bool ExecuteDgpu(bool enabled);
		void ApplyFanOffset(int percent, std::wstring& detail);
		bool ApplyEcFanMode(int stockMode);
		bool ApplyKeyboardSettings(int fnLock, int winKeyLock, int swapWinFn, std::wstring& detail);
		bool ApplyTouchpad(bool enabled, std::wstring& detail);
		bool ApplyCamera(bool enabled, std::wstring& detail);
		bool ApplyAirplane(bool enabled, std::wstring& detail);
		bool ApplyOverrideBootEffect(bool enabled, std::wstring& detail);
		bool ApplySleepTimer(bool enabled, int seconds, std::wstring& detail);
		bool ApplyFlexikey(int kb, int mouse, std::wstring& detail);
		bool ApplyBacklight(const std::wstring& op, int levelArg, int statusArg, std::wstring& detail);
		void HwLog(const wchar_t* text);

		Snapshot m_snapshot{};
		bool m_started = false;
		bool m_ready = false;              // WMI instance object acquired
		bool m_elevated = false;
		unsigned long m_lastPollTick = 0;
		int m_pollFailStreak = 0;          // consecutive failed Poll()s (batch 4 item 13)
		unsigned long m_lastMaxCheckTick = 0;

		// WMI COM (single-threaded helper; the WbemService is thread-local and
		// owns itself, so this is a non-owning pointer). The class object is
		// required for GetMethod (instances do not expose method definitions).
		WMI::WbemService* m_service = nullptr;
		ScopedComPtr<IWbemClassObject> m_class;
		ScopedComPtr<IWbemClassObject> m_instance;

		// InsydeDCHU.dll exports for AppSettings (profile persistence byte) and
		// the EC fan-mode byte (SetDCHU_Data command 121, stock fan setter).
		HMODULE m_hDchu = nullptr;
		DWORD(__stdcall* m_writeAppSettings)(DWORD, DWORD, DWORD, const UINT8*) = nullptr;
		DWORD(__stdcall* m_readAppSettings)(DWORD, DWORD, DWORD, UINT8*) = nullptr;
		DWORD(__stdcall* m_setDchuData)(DWORD, const UINT8*, DWORD) = nullptr;
		DWORD(__stdcall* m_setDchuDataEx)(DWORD, const UINT8*, DWORD, UINT8*) = nullptr;
		DWORD(__stdcall* m_getDchuDataBuffer)(DWORD, UINT8*, DWORD) = nullptr;

		// DCHU 13 capability block (read once at Start): keyboard type (byte 15)
		// and Override Boot Effect support (byte 43 bit 0).
		int m_kbType = -1;
		int m_bootEffectSupported = -1;

		// Standalone Fn engine setbacklight: existing Keyboard path (DCHU 103/244)
		// + callback that syncs the helper's applied-brightness tracking and
		// state.ini (one owner, command thread).
		Keyboard* m_keyboard = nullptr;
		std::function<void(bool, uint8_t, int, uint8_t)> m_backlightApplied;
		int m_backlightGetRaw = -1;   // DCHU 103 get-export readback of the last setbacklight

		// Command file bookkeeping.
		std::wstring m_cmdPath;
		std::wstring m_telemetryPath;
		unsigned long m_lastCmdGeneration = 0;
		unsigned long m_lastAckGeneration = 0;
		FILETIME m_lastCmdStamp{};
		bool m_cmdStampValid = false;

		// Fan control state.
		int m_fanMode = 0;                 // 0=auto 1=max 2=custom 3=iqst
		bool m_curveEnabled = false;
		std::vector<std::pair<int, int>> m_curve; // temp C -> duty %, sorted
		uint32_t m_lastWrittenDuty = 0;
		bool m_maxWritten = false;

		// GC6 registry cache.
		std::wstring m_nvidiaSubkey;       // empty until found
		bool m_nvidiaKeyLookupDone = false;

		// Staged OEM GPU tool (cc30wk.exe + DLLs, copied from the installed
		// CLEVOCO.FnhotkeysandOSD package - the WindowsApps original cannot be
		// spawned directly outside the package context).
		std::wstring m_gpuToolDir;
		bool m_gpuToolStaged = false;

		// Last command result, kept in every telemetry write so the GUI can
		// see command outcomes (the task-launched helper has no visible console).
		std::wstring m_lastAckDetail;
		unsigned long m_lastAckGenLogged = 0;
	};
}
