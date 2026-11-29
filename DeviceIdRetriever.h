#pragma once

// Created by DeviceIoControl

#include "stdafx.h"
#include "DeviceIds.h"

class DeviceIdRetriever
{
public:
	DeviceIdRetriever() = default;

	// IMPORTANT: Hard-coded until we have a stable method of retrieving this.
	// Setting CLEVO_KB_FAKE=1 routes to the fake communicator (no hardware writes)
	// so the GUI/helper pipeline can be exercised safely on any machine.
	uint32_t GetDeviceID()
	{
		wchar_t value[8] = {};
		const DWORD len = GetEnvironmentVariableW(L"CLEVO_KB_FAKE", value, 8);
		if (len > 0 && len < 8 && _wcsicmp(value, L"1") == 0)
		{
			return DEVICE_ID_FAKE;
		}

		return DEVICE_ID_NP50SXX;
		//return DEVICE_ID_P650RS_G;

		// For debugging purposes only.
		// return DEVICE_ID_FAKE;
	}

	~DeviceIdRetriever() = default;

private:

	HRESULT LoadKeyboardDeviceComInterface()
	{
		// ICppKeyboardDevice* pKbDevice = nullptr;
		// CoCreateInstance(__uuidof(CppKeyboardDevice), nullptr, CLSCTX::CLSCTX_LOCAL_SERVER, __uuidof(ICppKeyboardDevice), &pKbDevice);
		return S_OK;
	}

};