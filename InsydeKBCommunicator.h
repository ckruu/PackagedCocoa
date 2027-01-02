// Created by DeviceIoControl

#pragma once

#include "stdafx.h"
#include "AnimationTiming.h"
#include "IKeyboardCommunicator.h"

namespace Detail
{
	using T_SetDCHU_Data = DWORD(__stdcall*)(DWORD command, const UINT8* buffer, DWORD length);
	using T_GetDCHU_Data_Buffer = DWORD(__stdcall*)(DWORD command, UINT8* buffer, DWORD length);
	using T_WriteAppSettings = DWORD(__stdcall*)(DWORD dwPage, DWORD dwOffset, DWORD dwLength, const UINT8* pInBuffer);
}

class InsydeKBCommunicator
	: public IKeyboardCommunicator
{
public:
	InsydeKBCommunicator()
	{
		m_hInsydeDHCU = LoadLibraryW(L"InsydeDCHU.dll");
		if (!IS_HANDLE_VALID(m_hInsydeDHCU))
		{
			// The bare-name search already covers the exe folder, System32, the
			// working directory and PATH - but the GUI spawns this helper from
			// its own folder and a miss here used to mean every EC write
			// silently no-opped, so probe the exe folder explicitly as well.
			wchar_t exePath[MAX_PATH] = {};
			if (GetModuleFileNameW(nullptr, exePath, MAX_PATH) > 0)
			{
				const std::wstring folder(exePath);
				const size_t slash = folder.find_last_of(L"\\/");
				if (slash != std::wstring::npos)
				{
					m_hInsydeDHCU = LoadLibraryW((folder.substr(0, slash + 1) + L"InsydeDCHU.dll").c_str());
				}
			}
		}

		if (IS_HANDLE_VALID(m_hInsydeDHCU))
		{
			m_pfnSetDCHU_Data = reinterpret_cast<Detail::T_SetDCHU_Data>(GetProcAddress(m_hInsydeDHCU, "SetDCHU_Data"));
			m_pfnGetDCHU_Data_Buffer = reinterpret_cast<Detail::T_GetDCHU_Data_Buffer>(GetProcAddress(m_hInsydeDHCU, "GetDCHU_Data_Buffer"));
			m_pfnWriteAppSettings = reinterpret_cast<Detail::T_WriteAppSettings>(GetProcAddress(m_hInsydeDHCU, "WriteAppSettings"));
		}
	}

	bool IsReady() const override
	{
		return IS_HANDLE_VALID(m_hInsydeDHCU) && m_pfnSetDCHU_Data && m_pfnWriteAppSettings;
	}

	bool SetKeyboardColour(Zone zone, const Colour& colour) override
	{
		if (zone != Zone::ALL)
		{
			return false;
		}

		// Found in CLEVO Control Center v6.053
		const uint8_t mode = 8;

		const std::array<uint8_t, 4> dchuData {
			colour[INDEX_COLOUR_GREEN],
			colour[INDEX_COLOUR_RED],
			colour[INDEX_COLOUR_BLUE],
			0xF0
		};

		if (!Send(dchuData.data(), static_cast<DWORD>(dchuData.size())))
		{
			return false;
		}

		m_pfnWriteAppSettings(2, 81, static_cast<DWORD>(colour.size()), colour.data());
		m_pfnWriteAppSettings(2, 32, 1, &mode);

		return true;
	}

	// Backlight brightness, raw EC level 0 (dark) .. 255 (max).
	//
	// Encoding B (default): ARGS = 0xF4000000 | raw -> EC register FDAT=0x06 via
	// doorbell 0xCA. Same path as the legacy Clevo WMI brightness codes
	// (0xF400002F..0xF40000BF = 25/50/75/100%), so polarity is anchored:
	// higher raw value = brighter.
	//
	// Encoding A (define CLEVO_KB_BRIGHTNESS_ENCODING_A): 10 discrete levels via
	// ARGS = 0xD0000000 | (level << 12), EC value 0xFF - level * 25.
	bool SetBrightness(uint8_t raw) override
	{
#ifdef CLEVO_KB_BRIGHTNESS_ENCODING_A
		const uint32_t level = std::min<uint32_t>(9, (static_cast<uint32_t>(raw) * 10 + 127) / 255);
		const std::array<uint8_t, 4> dchuData{ 0x00, static_cast<uint8_t>(level << 4), 0x00, 0xD0 };
#else
		const std::array<uint8_t, 4> dchuData{ raw, 0x00, 0x00, 0xF4 };
#endif
		return Send(dchuData.data(), static_cast<DWORD>(dchuData.size()));
	}

	// Master keyboard power switch: ARGS = 0x40000000 | (enabled << 16) ->
	// FDAT = 0x0E (off) / 0x0D (on) via doorbell 0xC4.
	bool SetEnabled(bool enabled) override
	{
		const std::array<uint8_t, 4> dchuData{ 0x00, 0x00, static_cast<uint8_t>(enabled ? 0x01 : 0x00), 0x40 };
		return Send(dchuData.data(), static_cast<DWORD>(dchuData.size()));
	}

	// EXPERIMENTAL: hardware modes were removed - they had no effect on this keyboard.

	// Reads the keyboard-brightness block back through the DLL's get export.
	// The export's return-value convention is undocumented, so the result code
	// is exposed via LastGetResult and callers must calibrate against a known
	// written value before trusting the data. The block layout mirrors the
	// brightness SET payload: [0] = raw brightness, [3] = 0xF4 flag.
	bool TryReadBrightness(uint8_t& raw) override
	{
		if (!IS_HANDLE_VALID(m_hInsydeDHCU) || !m_pfnGetDCHU_Data_Buffer)
		{
			return false;
		}

		// GetDCHU_Data_Buffer writes length + 1 bytes (same trailing-byte
		// behavior CLEV-29 found on SetDCHU_DataEx): keep slack past 8.
		UINT8 block[16] = {};
		const DWORD result = m_pfnGetDCHU_Data_Buffer(103, block, 8);
		m_lastGetResult = result;
		m_lastGetFlag = block[3];
		raw = block[0];
		return true;
	}

	unsigned long LastGetResult() const override { return m_lastGetResult; }
	uint8_t LastGetFlag() const override { return m_lastGetFlag; }
	unsigned long LastWriteResult() const override { return m_lastSetResult; }

	bool SendKeyboardData(uint32_t data) override
	{
		std::array<uint8_t, 4> dchuData{};
		memcpy(dchuData.data(), &data, sizeof(dchuData));
		return Send(dchuData.data(), static_cast<DWORD>(dchuData.size()));
	}

	~InsydeKBCommunicator() override
	{
		if (IS_HANDLE_VALID(m_hInsydeDHCU))
		{
			FreeLibrary(m_hInsydeDHCU);
			m_pfnSetDCHU_Data = nullptr;
			m_pfnWriteAppSettings = nullptr;
		}
	}

private:
	// Every write funnels through here: the communicator refuses to send anything
	// unless InsydeDCHU.dll (and both exports) are present, and paces consecutive
	// writes so the EC mailbox is never hammered faster than KB_MIN_WRITE_INTERVAL_MS.
	bool Send(const uint8_t* buffer, DWORD length)
	{
		if (!IsReady())
		{
			return false;
		}

		PaceWrite();

		m_lastSetResult = m_pfnSetDCHU_Data(103, buffer, length);
		return true;
	}

	static void PaceWrite()
	{
		using clock = std::chrono::steady_clock;
		static clock::time_point s_lastWrite{};
		static bool s_initialised = false;

		const auto now = clock::now();

		if (s_initialised)
		{
			const auto elapsedMs = std::chrono::duration_cast<std::chrono::milliseconds>(now - s_lastWrite).count();
			if (elapsedMs < KB_MIN_STEP_MS)
			{
				Sleep(static_cast<DWORD>(KB_MIN_STEP_MS - elapsedMs));
			}
		}

		s_initialised = true;
		s_lastWrite = clock::now();
	}

	HMODULE m_hInsydeDHCU = nullptr;
	Detail::T_SetDCHU_Data m_pfnSetDCHU_Data = nullptr;
	Detail::T_GetDCHU_Data_Buffer m_pfnGetDCHU_Data_Buffer = nullptr;
	Detail::T_WriteAppSettings m_pfnWriteAppSettings = nullptr;
	DWORD m_lastGetResult = 0;
	UINT8 m_lastGetFlag = 0;
	DWORD m_lastSetResult = 0;
};