#include "stdafx.h"
#include "HardwareMonitor.h"
#include "Keyboard.h"
#include "WbemService.h"
#include <appmodel.h>
#include <cfgmgr32.h>

#pragma comment(lib, "cfgmgr32.lib")

namespace
{
	// Same state directory the keyboard side uses (%LOCALAPPDATA%\ClevoKb).
	std::wstring HardwareStateDirectory()
	{
		wchar_t localAppData[MAX_PATH] = {};
		const DWORD len = GetEnvironmentVariableW(L"LOCALAPPDATA", localAppData, MAX_PATH);
		if (len == 0 || len >= MAX_PATH)
		{
			return L".";
		}

		return std::wstring(localAppData) + L"\\ClevoKb";
	}

	std::wstring HardwareTrim(const std::wstring& value)
	{
		const auto first = value.find_first_not_of(L" \t\r\n");
		if (first == std::wstring::npos)
		{
			return {};
		}

		const auto last = value.find_last_not_of(L" \t\r\n");
		return value.substr(first, last - first + 1);
	}

	std::wstring HardwareLower(std::wstring value)
	{
		std::transform(value.begin(), value.end(), value.begin(), ::towlower);
		return value;
	}

	// Stock FnKey backlight duty table (spec-events.md §4.1): kbtype 6 ->
	// level 1..4 = 47/95/143/191; kbtype 38 -> 47/102/155/212.
	int HardwareBacklightDuty(int kbType, int level)
	{
		if (kbType == 38)
		{
			return level == 1 ? 47 : level == 2 ? 102 : level == 3 ? 155 : level == 4 ? 212 : 47;
		}

		return level == 1 ? 47 : level == 2 ? 95 : level == 3 ? 143 : level == 4 ? 191 : 47;
	}

	std::wstring HardwareReadIni(const wchar_t* file, const wchar_t* section, const wchar_t* key, const wchar_t* fallback)
	{
		wchar_t buffer[2048] = {};
		const DWORD len = GetPrivateProfileStringW(section, key, fallback, buffer, 2048, file);
		return std::wstring(buffer, len);
	}

	bool HardwareIsUserAdmin()
	{
		BOOL member = FALSE;
		SID_IDENTIFIER_AUTHORITY authority = SECURITY_NT_AUTHORITY;
		PSID adminGroup = nullptr;
		if (!AllocateAndInitializeSid(&authority, 2, SECURITY_BUILTIN_DOMAIN_RID,
			DOMAIN_ALIAS_RID_ADMINS, 0, 0, 0, 0, 0, 0, &adminGroup))
		{
			return false;
		}

		CheckTokenMembership(nullptr, adminGroup, &member);
		FreeSid(adminGroup);
		return member != FALSE;
	}

	// TUXEDO's clamp rule (confirmed necessary on this EC too): never write a
	// value inside the fan-off -> minimum-on dead zone.
	uint32_t HardwareClampDutyRaw(uint32_t percent)
	{
		const uint32_t raw = percent * 255u / 100u;
		if (raw <= 31)
		{
			return 0;
		}

		if (raw < 63)
		{
			return 63;
		}

		return raw;
	}

	// CC40's fan RPM formula (System page + fan status classes): the DCHU 12
	// buffer carries raw tach half-periods; RPM = round(60 / (5.565217391304348e-5
	// * raw) * 2). .NET Math.Round defaults to banker's rounding, hence nearbyint.
	uint32_t HardwareTachToRpm(uint32_t raw)
	{
		if (raw == 0)
		{
			return 0;
		}

		double rpm = 60.0 / (5.565217391304348e-5 * static_cast<double>(raw));
		rpm *= 2.0;
		const double rounded = std::nearbyint(rpm);
		return rounded > 0.0 ? static_cast<uint32_t>(rounded) : 0u;
	}

	// CC40's airplane state (state manager method 6) reads HKLM\SYSTEM\CurrentControlSet\Control\RadioManagement\SystemRadioState
	// (default value, default 0) for the airplane tile state.
	int HardwareReadAirplaneState()
	{
		HKEY key = nullptr;
		if (RegOpenKeyExW(HKEY_LOCAL_MACHINE,
			L"SYSTEM\\CurrentControlSet\\Control\\RadioManagement\\SystemRadioState",
			0, KEY_QUERY_VALUE, &key) != ERROR_SUCCESS)
		{
			return 0;
		}

		DWORD value = 0;
		DWORD size = sizeof(value);
		DWORD type = 0;
		const LONG rc = RegQueryValueExW(key, nullptr, nullptr, &type,
			reinterpret_cast<LPBYTE>(&value), &size);
		RegCloseKey(key);
		if (rc != ERROR_SUCCESS || type != REG_DWORD || size < sizeof(DWORD))
		{
			return 0;
		}

		return value != 0 ? 1 : 0;
	}

	// CC40's touchpad toggle compares the target against Windows'
	// PrecisionTouchPad\Status\Enabled before sending the chord.
	int HardwareReadTouchpadRegistry()
	{
		DWORD value = 0;
		DWORD size = sizeof(value);
		const LONG rc = RegGetValueW(HKEY_CURRENT_USER,
			L"Software\\Microsoft\\Windows\\CurrentVersion\\PrecisionTouchPad\\Status",
			L"Enabled", RRF_RT_REG_DWORD, nullptr, &value, &size);
		return rc == ERROR_SUCCESS && value != 0 ? 1 : 0;
	}

	// CC40 writes its notifications to the stock OutLog event log (source
	// PowerBIOSServer_Out, Information, event id 0): "cc40^f6/f7" for the
	// camera, "clevofnkey^206^0/1" for the touchpad. FnKey listens for the
	// camera pair (updates its state); both strings are what CC40 itself emits.
	void HardwareWriteOutLog(const wchar_t* message)
	{
		HANDLE source = RegisterEventSourceW(nullptr, L"PowerBIOSServer_Out");
		if (source == nullptr)
		{
			return;
		}

		LPCWSTR strings[1] = { message };
		ReportEventW(source, EVENTLOG_INFORMATION_TYPE, 0, 0, nullptr, 1, 0, strings, nullptr);
		DeregisterEventSource(source);
	}

	// CC40's touchpad toggle is the firmware chord
	// LCtrl + LWin + F24 (ACPI\MSFT0001), sent as a press then a release.
	void HardwareSendTouchpadChord()
	{
		keybd_event(17, 0, 0, 0);
		keybd_event(91, 0, 0, 0);
		keybd_event(135, 0, 0, 0);
		keybd_event(17, 0, KEYEVENTF_KEYUP, 0);
		keybd_event(91, 0, KEYEVENTF_KEYUP, 0);
		keybd_event(135, 0, KEYEVENTF_KEYUP, 0);
	}

	// InsydeAirplanemodehid.dll SetAirplaneMode(int): the OEM HID device
	// interface {6E59105F-34E7-4B3C-B676-C5C8233C008D}, IOCTL 0x322804 with a
	// one-byte mode. The interface does not exist on this machine (verified:
	// CM_Get_Device_Interface_List_SizeW returns an empty list), so the call
	// is a no-op here exactly as it is inside CC40 - the DCHU 121/26 + 109
	// writes do the actual switch.
	bool HardwareSetAirplaneModeHid(int mode)
	{
		GUID guid = { 0x6E59105F, 0x34E7, 0x4B3C, { 0xB6, 0x76, 0xC5, 0xC8, 0x23, 0x3C, 0x00, 0x8D } };
		ULONG length = 0;
		if (CM_Get_Device_Interface_List_SizeW(&length, &guid, nullptr, CM_GET_DEVICE_INTERFACE_LIST_PRESENT) != CR_SUCCESS
			|| length <= 1)
		{
			return false;
		}

		std::vector<wchar_t> paths(length);
		if (CM_Get_Device_Interface_ListW(&guid, nullptr, paths.data(), length, CM_GET_DEVICE_INTERFACE_LIST_PRESENT) != CR_SUCCESS)
		{
			return false;
		}

		HANDLE device = CreateFileW(paths.data(), GENERIC_READ | GENERIC_WRITE,
			FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING,
			FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OVERLAPPED, nullptr);
		if (device == INVALID_HANDLE_VALUE)
		{
			return false;
		}

		UINT8 input = static_cast<UINT8>(mode);
		DWORD returned = 0;
		const BOOL ok = DeviceIoControl(device, 0x322804, &input, 1, nullptr, 0, &returned, nullptr);
		CloseHandle(device);
		return ok != FALSE;
	}
}

namespace Hardware
{
	void LogLine(const wchar_t* text)
	{
		const std::wstring logPath = HardwareStateDirectory() + L"\\hardware.log";
		HANDLE file = CreateFileW(logPath.c_str(), FILE_APPEND_DATA,
			FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
			nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
		if (IS_HANDLE_VALID(file))
		{
			char line[512] = {};
			SYSTEMTIME st{};
			GetLocalTime(&st);
			sprintf_s(line, "[%02u-%02u %02u:%02u:%02u] %ls\r\n",
				st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond, text);
			DWORD written = 0;
			WriteFile(file, line, static_cast<DWORD>(strlen(line)), &written, nullptr);
			CloseHandle(file);
		}
	}

	Monitor& Monitor::Instance()
	{
		static Monitor s_monitor;
		return s_monitor;
	}

	void Monitor::Start()
	{
		if (m_started)
		{
			return;
		}

		m_started = true;
		m_elevated = HardwareIsUserAdmin();
		m_cmdPath = HardwareStateDirectory() + L"\\hardware-cmd.ini";
		m_telemetryPath = HardwareStateDirectory() + L"\\hardware.ini";

		// AppSettings exports (profile persistence byte, page 1 offset 1 - the
		// exact location Clevo Control Center's ReadPowerModeInsydeBuffer uses)
		// plus SetDCHU_Data for the EC fan-mode byte (command 121) and
		// SetDCHU_DataEx for the CC40 keyboard-settings package (command 4).
		m_hDchu = LoadLibraryW(L"InsydeDCHU.dll");
		if (IS_HANDLE_VALID(m_hDchu))
		{
			m_writeAppSettings = reinterpret_cast<DWORD(__stdcall*)(DWORD, DWORD, DWORD, const UINT8*)>(
				GetProcAddress(m_hDchu, "WriteAppSettings"));
			m_readAppSettings = reinterpret_cast<DWORD(__stdcall*)(DWORD, DWORD, DWORD, UINT8*)>(
				GetProcAddress(m_hDchu, "ReadAppSettings"));
			m_setDchuData = reinterpret_cast<DWORD(__stdcall*)(DWORD, const UINT8*, DWORD)>(
				GetProcAddress(m_hDchu, "SetDCHU_Data"));
			m_setDchuDataEx = reinterpret_cast<DWORD(__stdcall*)(DWORD, const UINT8*, DWORD, UINT8*)>(
				GetProcAddress(m_hDchu, "SetDCHU_DataEx"));
			m_getDchuDataBuffer = reinterpret_cast<DWORD(__stdcall*)(DWORD, UINT8*, DWORD)>(
				GetProcAddress(m_hDchu, "GetDCHU_Data_Buffer"));
		}

		// DCHU 13 capability block: byte 15 keyboard type, byte 43 bit 0
		// Override Boot Effect support (CC40's keyboard state class reads the
		// same block for its LED page: KB type 6 here, boot effect supported).
		if (m_getDchuDataBuffer)
		{
			// GetDCHU_Data_Buffer writes length + 1 bytes (the trailing byte
			// CLEV-29 caught on SetDCHU_DataEx); keep slack past 256.
			UINT8 info[260] = {};
			if (m_getDchuDataBuffer(13, info, 256) == 13)
			{
				m_kbType = info[15];
				if (m_kbType == 3 || m_kbType == 19 || m_kbType == 35 || m_kbType == 51 || m_kbType == 243)
				{
					m_kbType = 3;
				}

				m_bootEffectSupported = (info[43] & 1) ? 1 : 0;
				HwLog((std::wstring(L"dchu13: kbtype=") + std::to_wstring(m_kbType)
					+ L" bootEffectSupported=" + std::to_wstring(m_bootEffectSupported)).c_str());
			}
		}

		// Seed the fan mode from the EC's persisted AppSettings byte (page 4
		// offset 5; stock values 0 auto / 1 max / 6 custom / 9 IQST) so the
		// first GUI configure reconciles the EC with the app state instead of
		// leaving a stale boot mode (e.g. 9) behind "auto". Unknown bytes seed
		// -1 so the first configure forces a stock-mode write.
		if (m_readAppSettings)
		{
			UINT8 stored = 0xFF;
			if (m_readAppSettings(4, 5, 1, &stored) != 0)
			{
				m_fanMode = stored == 0 ? 0 : stored == 1 ? 1 : stored == 6 ? 2 : stored == 9 ? 3 : -1;
				HwLog((std::wstring(L"fanmode: seeded from appsettings byte=") + std::to_wstring(stored)
					+ L" -> mode=" + std::to_wstring(m_fanMode)).c_str());
			}
		}

		m_ready = EnsureWmi();

		WIN32_FILE_ATTRIBUTE_DATA attributes{};
		if (GetFileAttributesExW(m_cmdPath.c_str(), GetFileExInfoStandard, &attributes))
		{
			m_lastCmdStamp = attributes.ftLastWriteTime;
			m_cmdStampValid = true;
			m_lastCmdGeneration = GetPrivateProfileIntW(L"Command", L"Generation", 0, m_cmdPath.c_str());
			m_lastAckGeneration = m_lastCmdGeneration;
		}

		if (m_ready)
		{
			Poll();
		}
		WriteTelemetry(m_ready ? L"started" : L"wmi unavailable");

		printf("[ClevoKb] hardware: %ls (elevated=%d, dchu-appsettings=%d, dchu-set=%d, dchu-setex=%d)\n",
			m_ready ? L"ready" : L"WMI unavailable", m_elevated ? 1 : 0, m_readAppSettings ? 1 : 0,
			m_setDchuData ? 1 : 0, m_setDchuDataEx ? 1 : 0);
	}

	bool Monitor::EnsureWmi()
	{
		try
		{
			m_service = WMI::Get();
			m_class = m_service->GetWbemClassObject(L"CLEVO_GET");
			m_instance = m_service->GetWbemClassObject(L"CLEVO_GET.InstanceName='ACPI\\PNP0C14\\0_0'");
			return m_instance.IsValid() && m_class.IsValid();
		}
		catch (...)
		{
			m_service = nullptr;
			return false;
		}
	}

	uint32_t Monitor::ExecGet(const wchar_t* method, bool& ok)
	{
		ok = false;
		if (!m_ready)
		{
			return 0;
		}

		VARIANT value{};
		VariantInit(&value);
		VARIANT status{};
		VariantInit(&status);
		uint32_t result = 0;

		const auto out = m_service->ExecuteMethod(L"CLEVO_GET.InstanceName='ACPI\\PNP0C14\\0_0'", method, nullptr);
		if (out.IsValid() &&
			SUCCEEDED(out->Get(L"Data", 0, &value, nullptr, nullptr)) &&
			(value.vt == VT_I4 || value.vt == VT_UI4))
		{
			result = static_cast<uint32_t>(value.lVal);
			if (SUCCEEDED(out->Get(L"ReturnValue", 0, &status, nullptr, nullptr)) && status.vt == VT_BOOL)
			{
				ok = status.boolVal != VARIANT_FALSE;
			}
			else
			{
				ok = true;
			}
		}

		VariantClear(&value);
		VariantClear(&status);
		return result;
	}

	uint32_t Monitor::ExecSetU32(const wchar_t* method, uint32_t data, bool& ok)
	{
		ok = false;
		if (!m_ready)
		{
			return 0;
		}

		IWbemClassObject* inDef = nullptr;
		IWbemClassObject* inInst = nullptr;
		uint32_t echo = 0;

		if (FAILED(m_class->GetMethod(method, 0, &inDef, nullptr)) || !inDef)
		{
			return 0;
		}

		if (FAILED(inDef->SpawnInstance(0, &inInst)) || !inInst)
		{
			inDef->Release();
			return 0;
		}

		VARIANT value{};
		VariantInit(&value);
		value.vt = VT_I4;
		value.lVal = static_cast<LONG>(data);
		inInst->Put(L"Data", 0, &value, 0);
		VariantClear(&value);

		const auto out = m_service->ExecuteMethod(L"CLEVO_GET.InstanceName='ACPI\\PNP0C14\\0_0'", method, inInst);
		inInst->Release();
		inDef->Release();

		if (out.IsValid())
		{
			VARIANT echoValue{};
			VariantInit(&echoValue);
			if (SUCCEEDED(out->Get(L"Data1", 0, &echoValue, nullptr, nullptr)) &&
				(echoValue.vt == VT_I4 || echoValue.vt == VT_UI4))
			{
				echo = static_cast<uint32_t>(echoValue.lVal);
			}
			VariantClear(&echoValue);
			ok = true;
		}

		return echo;
	}

	uint32_t Monitor::ExecSetU64(const wchar_t* method, unsigned long long data, bool& ok)
	{
		ok = false;
		if (!m_ready)
		{
			return 0;
		}

		IWbemClassObject* inDef = nullptr;
		IWbemClassObject* inInst = nullptr;
		uint32_t echo = 0;

		if (FAILED(m_class->GetMethod(method, 0, &inDef, nullptr)) || !inDef)
		{
			return 0;
		}

		if (FAILED(inDef->SpawnInstance(0, &inInst)) || !inInst)
		{
			inDef->Release();
			return 0;
		}

		VARIANT value{};
		VariantInit(&value);
		// TalkECTime's payloads fit in 32 bits; CIM coerces the 64-bit probe
		// value, but a direct VT_I8 Put can type-mismatch the MOF param. Try
		// 32-bit first, fall back to 64-bit for wider callers.
		value.vt = VT_I4;
		value.lVal = static_cast<LONG>(data & 0xFFFFFFFFu);
		HRESULT put = inInst->Put(L"Data", 0, &value, 0);
		if (FAILED(put))
		{
			VariantClear(&value);
			VariantInit(&value);
			value.vt = VT_I8;
			value.llVal = static_cast<LONGLONG>(data);
			put = inInst->Put(L"Data", 0, &value, 0);
		}
		VariantClear(&value);
		if (FAILED(put))
		{
			inInst->Release();
			inDef->Release();
			return 0;
		}

		const auto out = m_service->ExecuteMethod(L"CLEVO_GET.InstanceName='ACPI\\PNP0C14\\0_0'", method, inInst);
		inInst->Release();
		inDef->Release();

		if (out.IsValid())
		{
			ok = true;
		}

		return echo;
	}

	void Monitor::FindNvidiaKey()
	{
		if (m_nvidiaKeyLookupDone)
		{
			return;
		}

		m_nvidiaKeyLookupDone = true;

		HKEY classKey = nullptr;
		if (RegOpenKeyExW(HKEY_LOCAL_MACHINE,
			L"SYSTEM\\CurrentControlSet\\Control\\Class\\{4d36e968-e325-11ce-bfc1-08002be10318}",
			0, KEY_READ, &classKey) != ERROR_SUCCESS)
		{
			return;
		}

		wchar_t name[64] = {};
		for (DWORD index = 0;; ++index)
		{
			DWORD nameLen = (DWORD)(sizeof(name) / sizeof(wchar_t));
			const DWORD result = RegEnumKeyExW(classKey, index, name, &nameLen,
				nullptr, nullptr, nullptr, nullptr);
			if (result == ERROR_NO_MORE_ITEMS)
			{
				break;
			}

			if (result != ERROR_SUCCESS)
			{
				// Some display-class subkeys deny enumeration; skip and continue.
				if (result == ERROR_ACCESS_DENIED)
				{
					continue;
				}

				break;
			}

			wchar_t provider[128] = {};
			DWORD size = sizeof(provider);
			if (RegGetValueW(HKEY_LOCAL_MACHINE,
				(L"SYSTEM\\CurrentControlSet\\Control\\Class\\{4d36e968-e325-11ce-bfc1-08002be10318}\\" + std::wstring(name)).c_str(),
				L"ProviderName", RRF_RT_REG_SZ, nullptr, provider, &size) == ERROR_SUCCESS
				&& wcsstr(provider, L"NVIDIA") != nullptr)
			{
				m_nvidiaSubkey = name;
				break;
			}
		}

		RegCloseKey(classKey);
	}

	bool Monitor::ReadGc6Flag(int& value)
	{
		FindNvidiaKey();
		if (m_nvidiaSubkey.empty())
		{
			return false;
		}

		const std::wstring path = L"SYSTEM\\CurrentControlSet\\Control\\Class\\{4d36e968-e325-11ce-bfc1-08002be10318}\\"
			+ m_nvidiaSubkey;
		DWORD data = 0;
		DWORD size = sizeof(data);
		if (RegGetValueW(HKEY_LOCAL_MACHINE, path.c_str(), L"EnableCoprocPowerControl",
			RRF_RT_REG_DWORD, nullptr, &data, &size) != ERROR_SUCCESS)
		{
			return false;
		}

		value = (data & 0x40) ? 1 : 0;
		return true;
	}

	bool Monitor::WriteGc6Flag(bool enabled)
	{
		FindNvidiaKey();
		if (m_nvidiaSubkey.empty() || !m_elevated)
		{
			return false;
		}

		const std::wstring path = L"SYSTEM\\CurrentControlSet\\Control\\Class\\{4d36e968-e325-11ce-bfc1-08002be10318}\\"
			+ m_nvidiaSubkey;
		HKEY key = nullptr;
		if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, path.c_str(), 0, KEY_READ | KEY_SET_VALUE, &key) != ERROR_SUCCESS)
		{
			return false;
		}

		DWORD data = 0;
		DWORD size = sizeof(data);
		if (RegQueryValueExW(key, L"EnableCoprocPowerControl", nullptr, nullptr,
			reinterpret_cast<LPBYTE>(&data), &size) != ERROR_SUCCESS)
		{
			data = 0;
		}

		data = enabled ? (data | 0x40u) : (data & ~0x40u);
		const bool ok = RegSetValueExW(key, L"EnableCoprocPowerControl", 0, REG_DWORD,
			reinterpret_cast<const BYTE*>(&data), sizeof(data)) == ERROR_SUCCESS;
		RegCloseKey(key);
		return ok;
	}

	// The OEM's own dGPU power tool: CLEVOCO.FnhotkeysandOSD's cc30wk.exe with
	// work item 0x0013 (0 = detach the dGPU, 1 = bring it back). This is exactly
	// what Clevo Control Center dispatches around its Power Saving confirmation
	// (verified live: the dGPU disappears from PnP/Task Manager and returns).
	// The WindowsApps original cannot be executed outside the package context,
	// so stage a copy (with its DLL dependencies) once and spawn that.
	bool Monitor::EnsureGpuTool()
	{
		if (m_gpuToolStaged)
		{
			return true;
		}

		m_gpuToolDir = HardwareStateDirectory() + L"\\gpu";
		const std::wstring exePath = m_gpuToolDir + L"\\cc30wk.exe";
		if (GetFileAttributesW(exePath.c_str()) != INVALID_FILE_ATTRIBUTES)
		{
			m_gpuToolStaged = true;
			return true;
		}

		// Package family name = name + publisher hash (version-independent).
		const wchar_t* family = L"CLEVOCO.FnhotkeysandOSD_6h6z29zh29qx0";
		UINT32 count = 0, bufferLen = 0;
		// The sizing call returns ERROR_INSUFFICIENT_BUFFER on purpose.
		LONG rc = GetPackagesByPackageFamily(family, &count, nullptr, &bufferLen, nullptr);
		HwLog((std::wstring(L"staging: family lookup rc=") + std::to_wstring(rc)
			+ L" count=" + std::to_wstring(count) + L" bufLen=" + std::to_wstring(bufferLen)).c_str());
		if ((rc != ERROR_SUCCESS && rc != ERROR_INSUFFICIENT_BUFFER) || count == 0 || bufferLen == 0)
		{
			return false;
		}

		std::vector<wchar_t> nameBuf(bufferLen);
		std::vector<PWSTR> namePtrs(count);
		rc = GetPackagesByPackageFamily(family, &count, namePtrs.data(), &bufferLen, nameBuf.data());
		HwLog((std::wstring(L"staging: enumerate rc=") + std::to_wstring(rc)
			+ L" count=" + std::to_wstring(count)).c_str());
		if (rc != ERROR_SUCCESS || count == 0)
		{
			return false;
		}

		// Multiple registered versions possible - the last entry is the newest.
		PCWSTR fullName = namePtrs[count - 1];
		UINT32 pathLen = 0;
		// Sizing call again returns ERROR_INSUFFICIENT_BUFFER on purpose.
		rc = GetPackagePathByFullName(fullName, &pathLen, nullptr);
		HwLog((std::wstring(L"staging: path sizing rc=") + std::to_wstring(rc)
			+ L" pathLen=" + std::to_wstring(pathLen)).c_str());
		if ((rc != ERROR_SUCCESS && rc != ERROR_INSUFFICIENT_BUFFER) || pathLen == 0)
		{
			return false;
		}

		std::vector<wchar_t> pathBuf(pathLen);
		rc = GetPackagePathByFullName(fullName, &pathLen, pathBuf.data());
		if (rc != ERROR_SUCCESS)
		{
			HwLog((std::wstring(L"staging: path fetch rc=") + std::to_wstring(rc)).c_str());
			return false;
		}

		const std::wstring srcDir = std::wstring(pathBuf.data()) + L"\\FnKey";
		if (GetFileAttributesW((srcDir + L"\\cc30wk.exe").c_str()) == INVALID_FILE_ATTRIBUTES)
		{
			printf("[ClevoKb] hardware: cc30wk.exe missing in %ls\n", srcDir.c_str());
			return false;
		}

		CreateDirectoryW(m_gpuToolDir.c_str(), nullptr);
		static const wchar_t* files[] = {
			L"cc30wk.exe", L"NVGPU_DLL.dll", L"InsydeDCHU.dll", L"GetProductdll.dll",
			L"HKFltrLib.dll", L"DataAddress.dll", L"msvcp140.dll", L"vcruntime140.dll", L"vcruntime140_1.dll",
		};
		bool allCopied = true;
		for (const wchar_t* file : files)
		{
			if (!CopyFileW((srcDir + L"\\" + file).c_str(), (m_gpuToolDir + L"\\" + file).c_str(), FALSE))
			{
				allCopied = false;
			}
		}

		// The vcruntime DLLs may be absent from the FnKey root (system-installed
		// runtime covers them) - what matters is cc30wk.exe plus its direct deps.
		m_gpuToolStaged = GetFileAttributesW(exePath.c_str()) != INVALID_FILE_ATTRIBUTES;
		HwLog((std::wstring(L"staging: copied=") + (m_gpuToolStaged ? L"1 from " : L"0 FAILED from ") + srcDir).c_str());
		printf("[ClevoKb] hardware: gpu tool staged=%d from %ls\n", m_gpuToolStaged ? 1 : 0, srcDir.c_str());
		return m_gpuToolStaged;
	}

	bool Monitor::ExecuteDgpu(bool enabled)
	{
		if (!EnsureGpuTool())
		{
			HwLog(L"dgpu: tool staging failed");
			return false;
		}

		if (!m_elevated)
		{
			HwLog(L"dgpu: helper not elevated");
			return false;
		}

		// Work item 0x0013: 0 = detach the dGPU, 1 = bring it back.
		const std::wstring cmdline = L"\"" + m_gpuToolDir + L"\\cc30wk.exe\" 0x0013 "
			+ (enabled ? L"1" : L"0");

		STARTUPINFOW si{};
		si.cb = sizeof(si);
		si.dwFlags = STARTF_USESHOWWINDOW;
		si.wShowWindow = SW_HIDE;
		PROCESS_INFORMATION pi{};
		std::vector<wchar_t> mutableCmd(cmdline.begin(), cmdline.end());
		mutableCmd.push_back(L'\0');
		if (!CreateProcessW(nullptr, mutableCmd.data(), nullptr, nullptr, FALSE,
			CREATE_NO_WINDOW, nullptr, m_gpuToolDir.c_str(), &si, &pi))
		{
			printf("[ClevoKb] hardware: gpu tool spawn failed (%lu)\n", GetLastError());
			return false;
		}

		WaitForSingleObject(pi.hProcess, 30000);
		DWORD exitCode = 0;
		GetExitCodeProcess(pi.hProcess, &exitCode);
		CloseHandle(pi.hThread);
		CloseHandle(pi.hProcess);
		HwLog((std::wstring(L"dgpu: cc30wk exit=") + std::to_wstring(exitCode)
			+ (enabled ? L" (restore)" : L" (detach)")).c_str());
		printf("[ClevoKb] hardware: dGPU %ls (exit %lu)\n", enabled ? L"enable" : L"disable", exitCode);
		return exitCode == 0;
	}

	// CCC's SetFanOffset (FanSpeedSetting.cs:945): percent 0-100 -> duty offset
	// 0-255 through SystemControlFunction sub 14, persisted at AppSettings page 4
	// offset 7. Verified live on this machine: the EC ramps the automatic duty
	// toward auto+offset (~8 duty steps per second) and back down on revert.
	void Monitor::ApplyFanOffset(int percent, std::wstring& detail)
	{
		const uint32_t raw = static_cast<uint32_t>(percent) * 255u / 100u;
		bool ok = false;
		ExecSetU32(L"SystemControlFunction", 0x0E000000u | raw, ok);

		bool persisted = false;
		if (ok && m_writeAppSettings)
		{
			const UINT8 stored = static_cast<UINT8>(percent);
			persisted = m_writeAppSettings(4, 7, 1, &stored) != 0;
		}

		detail = ok
			? std::wstring(L"fan offset ") + std::to_wstring(percent) + L"%" + (persisted ? L"" : L" (persist FAILED)")
			: L"fan offset FAILED";
		printf("[ClevoKb] hardware: fan offset %d%% raw=%lu ok=%d persisted=%d\n",
			percent, static_cast<unsigned long>(raw), ok ? 1 : 0, persisted ? 1 : 0);
	}

	// EC fan mode byte: the exact pair Clevo Control Center's fan setter issues
	// (the stock CC40 fan-mode class): SetDCHU_Data(121, {mode,0,0,1}, 4)
	// with byte 3 = sub-command 1, and WriteAppSettings(page 4, offset 5, 1,
	// mode) persistence. Stock mode values: 0 auto, 1 max, 3 noiseless,
	// 5 Max-Q, 6 custom, 9 IQST. The DLL returns the command number (121) when
	// the EC accepted the write; AppSettings is read back to prove the persist.
	bool Monitor::ApplyEcFanMode(int stockMode)
	{
		bool dchuOk = false;
		DWORD dchuRc = 0;
		if (m_setDchuData)
		{
			const UINT8 payload[4] = { static_cast<UINT8>(stockMode), 0, 0, 1 };
			dchuRc = m_setDchuData(121, payload, 4);
			dchuOk = dchuRc == 121;
		}

		bool persisted = false;
		UINT8 readback = 0xFF;
		if (m_writeAppSettings)
		{
			const UINT8 stored = static_cast<UINT8>(stockMode);
			persisted = m_writeAppSettings(4, 5, 1, &stored) != 0;
			if (persisted && m_readAppSettings)
			{
				persisted = m_readAppSettings(4, 5, 1, &readback) != 0 && readback == stored;
			}
		}

		HwLog((std::wstring(L"fanmode: dchu=") + (dchuOk ? L"ok" : L"FAILED")
			+ L" rc=" + std::to_wstring(dchuRc) + L" stock=" + std::to_wstring(stockMode)
			+ L" persist=" + (persisted ? L"ok" : L"FAILED")
			+ (persisted ? L"" : L" readback=" + std::to_wstring(readback))).c_str());
		printf("[ClevoKb] hardware: fanmode dchu=%d rc=%lu stock=%d persisted=%d\n",
			dchuOk ? 1 : 0, static_cast<unsigned long>(dchuRc), stockMode, persisted ? 1 : 0);
		return dchuOk && persisted;
	}

	// ---- CC40 home functions ------------------------------------------------
	// Every call below mirrors the stock CC40.exe state manager byte for byte
	// (reverse-engineered from the installed CLEVOCO.FnhotkeysandOSD 7.103.2.0
	// package): AppSettings offsets and encodings, DCHU commands and payloads.

	// Keyboard settings block: CC40 writes AppSettings(1,36,3) = [fnKeyLock,
	// winKeyLock, swapWinFn] (fn 1=on/2=off, win 2=on/1=off, swap 1=on/2=off)
	// and then the DCHU package SetDCHU_DataEx(4, {25, fn, win, swap, hc,
	// copilot, 0...}, 256, out). Offsets 43/44 (Hotkeys Control Center /
	// Copilot Lock) are preserved when present.
	bool Monitor::ApplyKeyboardSettings(int fnLock, int winKeyLock, int swapWinFn, std::wstring& detail)
	{
		if (!m_readAppSettings || !m_writeAppSettings)
		{
			detail = L"keysettings FAILED (dchu unavailable)";
			return false;
		}

		UINT8 current[3] = { 0, 0, 0 };
		if (m_readAppSettings(1, 36, 3, current) == 0)
		{
			detail = L"keysettings FAILED (read)";
			return false;
		}

		// Decode with CC40's defaults: an unknown byte leaves its bool false.
		const int fnCur = current[0] == 1 ? 1 : 0;
		const int winCur = current[1] == 2 ? 1 : 0;
		const int swapCur = current[2] == 1 ? 1 : 0;
		const int fn = fnLock >= 0 ? fnLock : fnCur;
		const int win = winKeyLock >= 0 ? winKeyLock : winCur;
		const int swap = swapWinFn >= 0 ? swapWinFn : swapCur;

		const UINT8 bytes[3] = {
			static_cast<UINT8>(fn ? 1 : 2),
			static_cast<UINT8>(win ? 2 : 1),
			static_cast<UINT8>(swap ? 1 : 2),
		};
		const bool written = m_writeAppSettings(1, 36, 3, bytes) != 0;

		UINT8 hotkeysCc = 0;
		UINT8 copilot = 0;
		UINT8 flag = 0;
		if (m_readAppSettings(1, 43, 1, &flag) != 0 && (flag == 1 || flag == 2))
		{
			hotkeysCc = flag;
		}
		flag = 0;
		if (m_readAppSettings(1, 44, 1, &flag) != 0 && (flag == 1 || flag == 2))
		{
			copilot = flag;
		}

		UINT8 package[256] = {};
		package[0] = 25;
		package[1] = bytes[0];
		package[2] = bytes[1];
		package[3] = bytes[2];
		package[4] = hotkeysCc;
		package[5] = copilot;
		// SetDCHU_DataEx copies each response entry plus one trailing byte
		// into the output pointer (257 bytes for a 256-byte payload; CC40's
		// 256-byte managed array absorbs it on the heap). Keep slack here so
		// the extra byte never reaches this frame's stack cookie.
		UINT8 response[1024] = {};
		DWORD packageRc = 0;
		if (m_setDchuDataEx)
		{
			packageRc = m_setDchuDataEx(4, package, 256, response);
		}

		UINT8 readback[3] = { 0, 0, 0 };
		const bool verified = m_readAppSettings(1, 36, 3, readback) != 0
			&& readback[0] == bytes[0] && readback[1] == bytes[1] && readback[2] == bytes[2];

		detail = std::wstring(L"keys fn=") + (fn ? L"on" : L"off")
			+ L" win=" + (win ? L"on" : L"off")
			+ L" swap=" + (swap ? L"on" : L"off")
			+ (written && verified ? L"" : L" FAILED");
		HwLog((std::wstring(L"keysettings: write=") + (written ? L"ok" : L"FAILED")
			+ L" package rc=" + std::to_wstring(packageRc)
			+ L" bytes=" + std::to_wstring(bytes[0]) + L"," + std::to_wstring(bytes[1]) + L"," + std::to_wstring(bytes[2])
			+ L" readback=" + std::to_wstring(readback[0]) + L"," + std::to_wstring(readback[1]) + L"," + std::to_wstring(readback[2])
			+ L" verified=" + (verified ? L"1" : L"0")).c_str());
		printf("[ClevoKb] hardware: keysettings fn=%d win=%d swap=%d write=%d packageRc=%lu verified=%d\n",
			fn, win, swap, written ? 1 : 0, static_cast<unsigned long>(packageRc), verified ? 1 : 0);
		return written && verified;
	}

	// Touchpad: CC40's toggle sends the firmware chord LCtrl+LWin+F24 when
	// Windows' PrecisionTouchPad\Status\Enabled differs from the target, logs
	// "clevofnkey^206^<0|1>" and writes the one byte AppSettings(1,10,1). The
	// AppSettings byte is always synced to the target so a registry/EC drift
	// repairs instead of sticking.
	bool Monitor::ApplyTouchpad(bool enabled, std::wstring& detail)
	{
		const int registry = HardwareReadTouchpadRegistry();
		const bool sendChord = enabled ? registry == 0 : registry == 1;
		if (sendChord)
		{
			HardwareSendTouchpadChord();
			HardwareWriteOutLog(enabled ? L"clevofnkey^206^1" : L"clevofnkey^206^0");
		}

		bool written = false;
		if (m_writeAppSettings)
		{
			const UINT8 value = enabled ? 1 : 0;
			written = m_writeAppSettings(1, 10, 1, &value) != 0;
		}

		UINT8 readback = 0xFF;
		const bool verified = m_readAppSettings && m_readAppSettings(1, 10, 1, &readback) != 0
			&& readback == (enabled ? 1 : 0);
		detail = std::wstring(L"touchpad ") + (enabled ? L"on" : L"off") + (written && verified ? L"" : L" FAILED");
		HwLog((std::wstring(L"touchpad: target=") + (enabled ? L"1" : L"0")
			+ L" registry=" + std::to_wstring(registry)
			+ L" chord=" + (sendChord ? L"sent" : L"skipped")
			+ L" write=" + (written ? L"ok" : L"FAILED")
			+ L" readback=" + std::to_wstring(readback)).c_str());
		printf("[ClevoKb] hardware: touchpad target=%d registry=%d chord=%d write=%d readback=%d\n",
			enabled ? 1 : 0, registry, sendChord ? 1 : 0, written ? 1 : 0, static_cast<int>(readback));
		return written && verified;
	}

	// Camera: CC40 SetCCD(val) = WriteAppSettings(1,6,1,[val]) +
	// SetDCHU_Data(34, {val,0,0,0}, 4); the tile handler then logs cc40^f7 (on)
	// / cc40^f6 (off), which FnKey listens for to update its own camera state.
	bool Monitor::ApplyCamera(bool enabled, std::wstring& detail)
	{
		if (!m_writeAppSettings || !m_setDchuData)
		{
			detail = L"camera FAILED (dchu unavailable)";
			return false;
		}

		const UINT8 value = enabled ? 1 : 0;
		const bool written = m_writeAppSettings(1, 6, 1, &value) != 0;
		const UINT8 payload[4] = { value, 0, 0, 0 };
		const DWORD dchuRc = m_setDchuData(34, payload, 4);
		HardwareWriteOutLog(enabled ? L"cc40^f7" : L"cc40^f6");

		UINT8 readback = 0xFF;
		const bool verified = m_readAppSettings && m_readAppSettings(1, 6, 1, &readback) != 0
			&& (readback != 0) == enabled;
		detail = std::wstring(L"camera ") + (enabled ? L"on" : L"off") + (written && dchuRc == 34 && verified ? L"" : L" FAILED");
		HwLog((std::wstring(L"camera: target=") + (enabled ? L"1" : L"0")
			+ L" write=" + (written ? L"ok" : L"FAILED")
			+ L" dchu34=" + std::to_wstring(dchuRc)
			+ L" readback=" + std::to_wstring(readback)).c_str());
		printf("[ClevoKb] hardware: camera target=%d write=%d dchu34=%lu readback=%d\n",
			enabled ? 1 : 0, written ? 1 : 0, static_cast<unsigned long>(dchuRc), static_cast<int>(readback));
		return written && dchuRc == 34 && verified;
	}

	// Airplane: CC40's toggle = SetDCHU_Data(121, {val,0,0,26}, 4) [sub-command
	// 26], SetAirplaneMode(val) (InsydeAirplanemodehid.dll; the HID interface
	// is absent on this machine, so a no-op) and SetDCHU_Data(109, {0,0,0,0}, 4).
	// Verified live: the registry SystemRadioState follows the 121/26 write.
	bool Monitor::ApplyAirplane(bool enabled, std::wstring& detail)
	{
		if (!m_setDchuData)
		{
			detail = L"airplane FAILED (dchu unavailable)";
			return false;
		}

		const UINT8 value = enabled ? 1 : 0;
		const UINT8 sub[4] = { value, 0, 0, 26 };
		const DWORD rc121 = m_setDchuData(121, sub, 4);
		const bool hid = HardwareSetAirplaneModeHid(value);
		const UINT8 refresh[4] = { 0, 0, 0, 0 };
		const DWORD rc109 = m_setDchuData(109, refresh, 4);

		detail = std::wstring(L"airplane ") + (enabled ? L"on" : L"off")
			+ (rc121 == 121 && rc109 == 109 ? L"" : L" FAILED");
		HwLog((std::wstring(L"airplane: target=") + (enabled ? L"1" : L"0")
			+ L" dchu121=" + std::to_wstring(rc121)
			+ L" hid=" + (hid ? L"ok" : L"absent")
			+ L" dchu109=" + std::to_wstring(rc109)).c_str());
		printf("[ClevoKb] hardware: airplane target=%d dchu121=%lu hid=%d dchu109=%lu\n",
			enabled ? 1 : 0, static_cast<unsigned long>(rc121), hid ? 1 : 0, static_cast<unsigned long>(rc109));
		return rc121 == 121 && rc109 == 109;
	}

	// Override Boot Effect: CC40's LED keyboard state class SetOverrideBootEffect
	// = SetDCHU_Data(121, {val,0,0,30}, 4) [sub-command 30] then
	// WriteAppSettings(2,7,1,[val]) (address 519). The checkbox only exists when
	// DCHU 13 byte 43 bit 0 is set; the helper refuses the write otherwise.
	bool Monitor::ApplyOverrideBootEffect(bool enabled, std::wstring& detail)
	{
		if (!m_setDchuData || !m_writeAppSettings || !m_readAppSettings)
		{
			detail = L"boot effect FAILED (dchu unavailable)";
			return false;
		}

		if (m_bootEffectSupported != 1)
		{
			detail = L"boot effect FAILED (unsupported)";
			return false;
		}

		const UINT8 value = enabled ? 1 : 0;
		const UINT8 payload[4] = { value, 0, 0, 30 };
		const DWORD dchuRc = m_setDchuData(121, payload, 4);
		const bool written = m_writeAppSettings(2, 7, 1, &value) != 0;

		UINT8 readback = 0xFF;
		const bool verified = m_readAppSettings(2, 7, 1, &readback) != 0 && readback == value;

		detail = std::wstring(L"boot effect ") + (enabled ? L"on" : L"off")
			+ (dchuRc == 121 && written && verified ? L"" : L" FAILED");
		HwLog((std::wstring(L"booteffect: target=") + (enabled ? L"1" : L"0")
			+ L" dchu121=" + std::to_wstring(dchuRc)
			+ L" write=" + (written ? L"ok" : L"FAILED")
			+ L" readback=" + std::to_wstring(readback)
			+ L" verified=" + (verified ? L"1" : L"0")).c_str());
		printf("[ClevoKb] hardware: booteffect target=%d dchu121=%lu write=%d readback=%d\n",
			enabled ? 1 : 0, static_cast<unsigned long>(dchuRc), written ? 1 : 0, static_cast<int>(readback));
		return dchuRc == 121 && written && verified;
	}

	// Keyboard Sleep timer: CC40's state class SetSleepTimer(seconds) /
	// DisableSleepTimer:
	//   1. SetDCHU_Data(121, {0xFF, lo(seconds), hi(seconds), 24}, 4) for enable
	//      (value = (seconds << 8) + 255, sub-command 24) or {0,0,0,24} for off
	//   2. WriteAppSettings(2,37,3,[H,M,S]) then WriteAppSettings(2,36,1,[status])
	//   3. re-read AppSettings(2,35) brightness level and (2,80) keyboard status;
	//      when enabled, re-apply the level through SetDCHU_Data(103,{duty,0,0,244},4)
	//      (level 1..4 -> 47/95/143/191, or 47/102/155/212 for KB type 38) and
	//      persist the brightness/status bytes again.
	bool Monitor::ApplySleepTimer(bool enabled, int seconds, std::wstring& detail)
	{
		if (!m_setDchuData || !m_writeAppSettings || !m_readAppSettings)
		{
			detail = L"sleep timer FAILED (dchu unavailable)";
			return false;
		}

		seconds = std::min(7199, std::max(5, seconds));
		const int hours = seconds / 3600;
		const int minutes = (seconds / 60) % 60;
		const int secs = seconds % 60;

		UINT8 payload[4] = { 0, 0, 0, 24 };
		if (enabled)
		{
			const uint32_t value = (static_cast<uint32_t>(seconds) << 8) | 0xFFu;
			payload[0] = static_cast<UINT8>(value & 0xFF);
			payload[1] = static_cast<UINT8>((value >> 8) & 0xFF);
			payload[2] = static_cast<UINT8>((value >> 16) & 0xFF);
		}

		const DWORD timerRc = m_setDchuData(121, payload, 4);

		UINT8 hms[3] = { static_cast<UINT8>(hours), static_cast<UINT8>(minutes), static_cast<UINT8>(secs) };
		const bool secondsWritten = m_writeAppSettings(2, 37, 3, hms) != 0;
		const UINT8 status = enabled ? 1 : 0;
		const bool statusWritten = m_writeAppSettings(2, 36, 1, &status) != 0;

		UINT8 level = 0;
		UINT8 kbStatus = 0;
		const bool readLevel = m_readAppSettings(2, 35, 1, &level) != 0;
		const bool readKbStatus = m_readAppSettings(2, 80, 1, &kbStatus) != 0;
		DWORD brightnessRc = 0;
		bool brightnessApplied = true;
		if (readLevel && readKbStatus && kbStatus != 0)
		{
			const uint32_t duty = (m_kbType == 38)
				? (level == 1 ? 47u : level == 2 ? 102u : level == 3 ? 155u : level == 4 ? 212u : 47u)
				: (level == 1 ? 47u : level == 2 ? 95u : level == 3 ? 143u : level == 4 ? 191u : 0u);
			const UINT8 brightness[4] = { static_cast<UINT8>(duty & 0xFF), 0, 0, 244 };
			brightnessRc = m_setDchuData(103, brightness, 4);
			UINT8 storedLevel = level;
			UINT8 storedStatus = 1;
			const bool levelPersisted = m_writeAppSettings(2, 35, 1, &storedLevel) != 0;
			const bool statusPersisted = m_writeAppSettings(2, 80, 1, &storedStatus) != 0;
			brightnessApplied = brightnessRc == 103 && levelPersisted && statusPersisted;
		}

		UINT8 statusRb = 0xFF;
		UINT8 hmsRb[3] = { 0, 0, 0 };
		const bool statusVerified = m_readAppSettings(2, 36, 1, &statusRb) != 0 && statusRb == status;
		const bool secondsVerified = m_readAppSettings(2, 37, 3, hmsRb) != 0
			&& hmsRb[0] == hms[0] && hmsRb[1] == hms[1] && hmsRb[2] == hms[2];

		const bool ok = timerRc == 121 && secondsWritten && statusWritten
			&& statusVerified && secondsVerified && brightnessApplied;

		std::wstring text = enabled
			? (L"sleep timer " + std::to_wstring(seconds) + L"s on")
			: std::wstring(L"sleep timer off");
		if (!ok)
		{
			text += L" FAILED";
		}
		detail = text;

		HwLog((std::wstring(L"sleeptimer: target=") + (enabled ? L"1" : L"0")
			+ L" seconds=" + std::to_wstring(seconds)
			+ L" dchu121=" + std::to_wstring(timerRc)
			+ L" write549=" + (secondsWritten ? L"ok" : L"FAILED")
			+ L" write548=" + (statusWritten ? L"ok" : L"FAILED")
			+ L" level=" + std::to_wstring(level)
			+ L" kbstatus=" + std::to_wstring(kbStatus)
			+ L" dchu103=" + std::to_wstring(brightnessRc)
			+ L" readback=" + std::to_wstring(statusRb) + L"/" + std::to_wstring(hmsRb[0])
			+ L"," + std::to_wstring(hmsRb[1]) + L"," + std::to_wstring(hmsRb[2])
			+ L" verified=" + (ok ? L"1" : L"0")).c_str());
		printf("[ClevoKb] hardware: sleeptimer target=%d seconds=%d dchu121=%lu dchu103=%lu write=%d verified=%d\n",
			enabled ? 1 : 0, seconds, static_cast<unsigned long>(timerRc),
			static_cast<unsigned long>(brightnessRc), (secondsWritten && statusWritten) ? 1 : 0, ok ? 1 : 0);
		return ok;
	}

	// Flexikey enable bits: CC40 writes AppSettings(1,8) keyboard enable and
	// (1,9) mouse enable (byte 0/1) and re-applies the kb.dll filters. The
	// helper owns the elevated InsydeDCHU path; each written byte is read back.
	bool Monitor::ApplyFlexikey(int kb, int mouse, std::wstring& detail)
	{
		if (!m_readAppSettings || !m_writeAppSettings)
		{
			detail = L"flexikey FAILED (dchu unavailable)";
			return false;
		}

		auto writeBit = [this](int offset, int value) -> bool
		{
			const UINT8 byte = value != 0 ? 1 : 0;
			if (m_writeAppSettings(1, static_cast<DWORD>(offset), 1, &byte) == 0)
			{
				return false;
			}
			UINT8 readback = 0xFF;
			return m_readAppSettings(1, static_cast<DWORD>(offset), 1, &readback) != 0 && readback == byte;
		};

		bool ok = true;
		if (kb >= 0)
		{
			ok = writeBit(8, kb) && ok;
		}
		if (mouse >= 0)
		{
			ok = writeBit(9, mouse) && ok;
		}

		UINT8 kbRb = 0xFF;
		UINT8 mouseRb = 0xFF;
		const bool kbRead = m_readAppSettings(1, 8, 1, &kbRb) != 0;
		const bool mouseRead = m_readAppSettings(1, 9, 1, &mouseRb) != 0;
		if (!kbRead || !mouseRead)
		{
			ok = false;
		}
		if (kb >= 0 && kbRead && (kbRb == 1 ? 1 : 0) != (kb != 0 ? 1 : 0))
		{
			ok = false;
		}
		if (mouse >= 0 && mouseRead && (mouseRb == 1 ? 1 : 0) != (mouse != 0 ? 1 : 0))
		{
			ok = false;
		}

		detail = std::wstring(ok ? L"flexikey kb=" : L"flexikey FAILED kb=")
			+ std::to_wstring(kbRead ? static_cast<int>(kbRb) : -1)
			+ L" mouse=" + std::to_wstring(mouseRead ? static_cast<int>(mouseRb) : -1);

		HwLog((std::wstring(L"flexikey: target kb=") + std::to_wstring(kb)
			+ L" mouse=" + std::to_wstring(mouse)
			+ L" readback kb=" + std::to_wstring(kbRead ? static_cast<int>(kbRb) : -1)
			+ L" mouse=" + std::to_wstring(mouseRead ? static_cast<int>(mouseRb) : -1)
			+ L" verified=" + (ok ? L"1" : L"0")).c_str());
		printf("[ClevoKb] hardware: flexikey kb=%d mouse=%d verified=%d\n", kb, mouse, ok ? 1 : 0);
		return ok;
	}

	// Fn-key backlight action (spec-events.md §4.1/§4.2): reads the stock
	// AppSettings (2,80) status / (2,35) level, applies the stock duty table
	// through the existing Keyboard path (DCHU(103, {duty,0,0,0xF4}, 4) - the
	// same call stock FnKey makes as DCHU(103,244,duty)), persists status/level
	// with WS(2,80)/WS(2,35), updates the helper's applied-brightness tracking
	// and state.ini via the callback (one owner), reads back AppSettings + the
	// DCHU 103 get export and acks with "backlight status=.. level=.. duty=..".
	// No mode-package (DCHU 103/224) write: the colour/mode state is untouched.
	bool Monitor::ApplyBacklight(const std::wstring& op, int levelArg, int statusArg, std::wstring& detail)
	{
		if (!m_readAppSettings || !m_writeAppSettings || !m_setDchuData)
		{
			detail = L"backlight FAILED (dchu unavailable)";
			return false;
		}

		if (m_keyboard == nullptr)
		{
			detail = L"backlight FAILED (keyboard unavailable)";
			return false;
		}

		UINT8 statusByte = 0xFF;
		UINT8 levelByte = 0xFF;
		if (m_readAppSettings(2, 80, 1, &statusByte) == 0)
		{
			detail = L"backlight FAILED (read status)";
			return false;
		}

		if (m_readAppSettings(2, 35, 1, &levelByte) == 0)
		{
			detail = L"backlight FAILED (read level)";
			return false;
		}

		const int oldStatus = statusByte != 0 ? 1 : 0;
		const int oldLevel = (levelByte >= 1 && levelByte <= 4) ? static_cast<int>(levelByte) : 4;
		int newStatus = oldStatus;
		int newLevel = oldLevel;

		if (op == L"toggle")
		{
			newStatus = oldStatus != 0 ? 0 : 1;
		}
		else if (op == L"dim")
		{
			newLevel = oldLevel > 1 ? oldLevel - 1 : 1;
			newStatus = 1;
		}
		else if (op == L"bright")
		{
			newLevel = oldLevel < 4 ? oldLevel + 1 : 4;
			newStatus = 1;
		}
		else if (op == L"setlevel")
		{
			newLevel = std::min(4, std::max(1, levelArg));
			newStatus = 1;
		}
		else if (op == L"setstatus")
		{
			const int requested = statusArg >= 0 ? statusArg : levelArg;
			newStatus = requested > 0 ? 1 : 0;
		}
		else
		{
			detail = L"backlight FAILED (op)";
			return false;
		}

		const int levelDuty = HardwareBacklightDuty(m_kbType, newLevel);
		const int duty = newStatus != 0 ? levelDuty : 0;
		const UINT8 levelByteNew = static_cast<UINT8>(newLevel);
		const UINT8 statusByteNew = static_cast<UINT8>(newStatus);

		const bool levelWritten = m_writeAppSettings(2, 35, 1, &levelByteNew) != 0;
		const bool statusWritten = m_writeAppSettings(2, 80, 1, &statusByteNew) != 0;

		// Existing Keyboard path: InsydeKBCommunicator::SetBrightness sends
		// SetDCHU_Data(103, {duty, 0, 0, 0xF4}, 4) = stock DCHU(103,244,duty).
		const bool dutySent = m_keyboard->SetBrightness(static_cast<uint8_t>(duty));
		const unsigned long dchuRc = m_keyboard->LastWriteResult();
		const bool dutyAccepted = dutySent && dchuRc == 103;

		// DCHU 103 get-export readback (semantics undocumented; logged only).
		uint8_t getRaw = 0;
		const bool getRead = m_keyboard->TryReadBrightness(getRaw);
		if (getRead)
		{
			m_backlightGetRaw = static_cast<int>(getRaw);
		}

		UINT8 rbStatus = 0xFF;
		UINT8 rbLevel = 0xFF;
		const bool statusRead = m_readAppSettings(2, 80, 1, &rbStatus) != 0 && rbStatus == statusByteNew;
		const bool levelRead = m_readAppSettings(2, 35, 1, &rbLevel) != 0 && rbLevel == levelByteNew;

		if (m_backlightApplied)
		{
			m_backlightApplied(newStatus != 0, static_cast<uint8_t>(duty), newLevel, static_cast<uint8_t>(levelDuty));
		}

		const bool ok = levelWritten && statusWritten && dutyAccepted && statusRead && levelRead;

		wchar_t text[160] = {};
		swprintf_s(text, L"backlight status=%d level=%d duty=%d%s",
			newStatus, newLevel, duty, ok ? L"" : L" FAILED");
		detail = text;

		HwLog((std::wstring(L"backlight: op=") + op
			+ L" old=" + std::to_wstring(oldStatus) + L"/" + std::to_wstring(oldLevel)
			+ L" -> status=" + std::to_wstring(newStatus) + L" level=" + std::to_wstring(newLevel)
			+ L" duty=" + std::to_wstring(duty)
			+ L" write lvl=" + (levelWritten ? L"ok" : L"FAILED")
			+ L" st=" + (statusWritten ? L"ok" : L"FAILED")
			+ L" dchu103=" + (dutyAccepted ? L"ok rc=" : L"FAILED rc=") + std::to_wstring(dchuRc)
			+ L" get=" + (getRead ? std::to_wstring(static_cast<int>(getRaw)) : std::wstring(L"n/a"))
			+ L"/rc=" + std::to_wstring(m_keyboard->LastGetResult())
			+ L" flag=" + std::to_wstring(static_cast<int>(m_keyboard->LastGetFlag()))
			+ L" readback=" + std::to_wstring(rbStatus) + L"/" + std::to_wstring(rbLevel)
			+ L" verified=" + (ok ? L"1" : L"0")).c_str());
		printf("[ClevoKb] hardware: backlight op=%ls status=%d level=%d duty=%d ok=%d\n",
			op.c_str(), newStatus, newLevel, duty, ok ? 1 : 0);
		return ok;
	}

	void Monitor::Poll()
	{
		Snapshot snapshot{};
		snapshot.elevated = m_elevated;
		snapshot.tick = GetTickCount64();

		bool ok = false;
		const uint32_t fan1 = ExecGet(L"Fan1Info", ok);
		if (!ok)
		{
			// Batch 4 item 13: a single failed EC/WMI read used to zero the whole
			// snapshot, which the GUI surfaced as "Hardware control unavailable"
			// for one second before the next good poll. Transient failures are
			// smoothed: keep reporting the last good snapshot while it is younger
			// than 10 s, log every failure, and only flip to invalid (wmi-denied)
			// once the failure is sustained.
			m_pollFailStreak++;
			const bool retain = m_snapshot.valid &&
				(GetTickCount64() - m_snapshot.tick) < 10000ull;
			HwLog((std::wstring(L"poll fail: Fan1Info streak=") + std::to_wstring(m_pollFailStreak) +
				(retain ? L" (retaining last good snapshot)" : L" (snapshot invalid now)")).c_str());
			if (retain)
			{
				return;
			}
			m_snapshot = snapshot;
			return;
		}

		snapshot.valid = true;
		m_pollFailStreak = 0;
		snapshot.fan1Duty = fan1 & 0xFFu;
		snapshot.fan1Temp = static_cast<int8_t>((fan1 >> 16) & 0xFFu);

		const uint32_t fan2 = ExecGet(L"Fan2Info", ok);
		snapshot.fan2Duty = fan2 & 0xFFu;
		snapshot.fan2Temp = static_cast<int8_t>((fan2 >> 16) & 0xFFu);

		// Fan RPM: CC40's DCHU 12 buffer (read every second by its fan-status
		// class): fan1 raw = bytes 3:2, fan2 raw = bytes 5:4, scaled by CC40's
		// RPM formula. The WMI GetFan12RPM tach words are not calibrated RPM.
		if (m_getDchuDataBuffer)
		{
			// +1 trailing byte written by the DLL: keep slack past 256.
			UINT8 fanBuf[260] = {};
			if (m_getDchuDataBuffer(12, fanBuf, 256) == 12)
			{
				const uint32_t raw1 = static_cast<uint32_t>(fanBuf[3]) + (static_cast<uint32_t>(fanBuf[2]) << 8);
				const uint32_t raw2 = static_cast<uint32_t>(fanBuf[5]) + (static_cast<uint32_t>(fanBuf[4]) << 8);
				snapshot.rpm1 = HardwareTachToRpm(raw1);
				snapshot.rpm2 = HardwareTachToRpm(raw2);
			}
		}

		const uint32_t charge = ExecGet(L"GetChargingStatus", ok);
		snapshot.chargeStatus = static_cast<int>(charge & 0x1u);
		snapshot.chargeStart = static_cast<int>((charge >> 8) & 0xFFu);
		snapshot.chargeEnd = static_cast<int>((charge >> 16) & 0xFFu);

		if (m_readAppSettings)
		{
			UINT8 profile = 0xFF;
			if (m_readAppSettings(1, 1, 1, &profile) != 0 && profile <= 4)
			{
				snapshot.profile = static_cast<int>(profile);
			}

			// Fan offset percent (CCC stores 0-100 here; 0xFF = never set).
			UINT8 offset = 0xFF;
			if (m_readAppSettings(4, 7, 1, &offset) != 0 && offset <= 100)
			{
				snapshot.fanOffset = static_cast<int>(offset);
			}

			// EC fan-mode byte (page 4 offset 5; same read as the startup seed
			// above). Passive readback: lets the GUI's Stash-mode OSD see the
			// firmware's Fn+F1 fan-mode toggle.
			UINT8 fanMode = 0xFF;
			if (m_readAppSettings(4, 5, 1, &fanMode) != 0)
			{
				snapshot.ecFanMode = static_cast<int>(fanMode);
			}

			// CC40 home functions: keyboard settings block (1,36..38), camera
			// (1,6) and touchpad (1,10). Encodings match CC40's state reads:
			// Fn-key Lock 1=on/2=off, Win key lock 2=on/1=off, Swap Win-Fn
			// 1=on/2=off, Camera 0=off else on, Touchpad 1=on.
			UINT8 keys[3] = { 0, 0, 0 };
			if (m_readAppSettings(1, 36, 3, keys) != 0)
			{
				snapshot.fnLock = keys[0] == 1 ? 1 : keys[0] == 2 ? 0 : -1;
				snapshot.winKeyLock = keys[1] == 2 ? 1 : keys[1] == 1 ? 0 : -1;
				snapshot.swapWinFn = keys[2] == 1 ? 1 : keys[2] == 2 ? 0 : -1;
			}

			UINT8 camera = 0xFF;
			if (m_readAppSettings(1, 6, 1, &camera) != 0)
			{
				snapshot.camera = camera == 0 ? 0 : 1;
			}

			UINT8 touchpad = 0xFF;
			if (m_readAppSettings(1, 10, 1, &touchpad) != 0)
			{
				snapshot.touchpad = touchpad == 1 ? 1 : 0;
			}

			// CC40 LED keyboard page state: Override Boot Effect at AppSettings
			// (2,7) [address 519], Keyboard Sleep timer status at (2,36) [548]
			// and duration H/M/S at (2,37) [549] (values under 5 s read as 30).
			UINT8 bootEffect = 0xFF;
			if (m_readAppSettings(2, 7, 1, &bootEffect) != 0 && (bootEffect == 0 || bootEffect == 1))
			{
				snapshot.overrideBootEffect = static_cast<int>(bootEffect);
			}

			UINT8 sleepEnabled = 0xFF;
			if (m_readAppSettings(2, 36, 1, &sleepEnabled) != 0 && (sleepEnabled == 0 || sleepEnabled == 1))
			{
				snapshot.sleepTimerEnabled = static_cast<int>(sleepEnabled);
			}

			UINT8 hms[3] = { 0, 0, 0 };
			if (m_readAppSettings(2, 37, 3, hms) != 0)
			{
				int seconds = (static_cast<int>(hms[0]) * 60 + static_cast<int>(hms[1])) * 60 + static_cast<int>(hms[2]);
				if (seconds < 5)
				{
					seconds = 30;
				}
				snapshot.sleepTimerSeconds = seconds;
			}

			// Flexikey enable bits: CC40 reads/writes AppSettings (1,8) for the
			// keyboard filter and (1,9) for the mouse filter (values 0/1).
			UINT8 flexikeyKb = 0xFF;
			if (m_readAppSettings(1, 8, 1, &flexikeyKb) != 0)
			{
				snapshot.flexikeyKb = flexikeyKb == 1 ? 1 : 0;
			}
			UINT8 flexikeyMouse = 0xFF;
			if (m_readAppSettings(1, 9, 1, &flexikeyMouse) != 0)
			{
				snapshot.flexikeyMouse = flexikeyMouse == 1 ? 1 : 0;
			}

			// Backlight state (stock FnKey model): AppSettings (2,80) status
			// 0/1 and (2,35) level 1..4; duty from the stock table (kbtype 6:
			// 47/95/143/191, kbtype 38: 47/102/155/212), 0 when off.
			UINT8 blStatus = 0xFF;
			UINT8 blLevel = 0xFF;
			if (m_readAppSettings(2, 80, 1, &blStatus) != 0 && (blStatus == 0 || blStatus == 1))
			{
				snapshot.backlightStatus = static_cast<int>(blStatus);
			}
			if (m_readAppSettings(2, 35, 1, &blLevel) != 0 && blLevel >= 1 && blLevel <= 4)
			{
				snapshot.backlightLevel = static_cast<int>(blLevel);
			}
			if (snapshot.backlightStatus >= 0 && snapshot.backlightLevel >= 1)
			{
				snapshot.backlightDuty = snapshot.backlightStatus != 0
					? HardwareBacklightDuty(m_kbType, snapshot.backlightLevel)
					: 0;
			}
		}

		ReadGc6Flag(snapshot.gc6Flag);
		snapshot.airplane = HardwareReadAirplaneState();
		snapshot.bootEffectSupported = m_bootEffectSupported;

		m_snapshot = snapshot;
	}

	void Monitor::RunCurve()
	{
		// Only the custom mode drives duty from the curve; IQST/auto/max belong
		// to the EC, so a stale CurveEnabled byte must never override them.
		if (m_fanMode != 2 || !m_curveEnabled || m_curve.empty() || !m_snapshot.valid)
		{
			return;
		}

		if (m_snapshot.fan1Temp < 0 && m_snapshot.fan2Temp < 0)
		{
			return;
		}

		auto evaluate = [this](int temp) -> uint32_t
		{
			if (temp < 0)
			{
				return 0;
			}

			if (temp <= m_curve.front().first)
			{
				return HardwareClampDutyRaw(static_cast<uint32_t>(m_curve.front().second));
			}

			for (size_t i = 0; i + 1 < m_curve.size(); ++i)
			{
				const auto& a = m_curve[i];
				const auto& b = m_curve[i + 1];
				if (temp <= b.first)
				{
					const float t = static_cast<float>(temp - a.first) / static_cast<float>(b.first - a.first);
					const float duty = static_cast<float>(a.second)
						+ (static_cast<float>(b.second) - static_cast<float>(a.second)) * t;
					return HardwareClampDutyRaw(static_cast<uint32_t>(duty + 0.5f));
				}
			}

			return HardwareClampDutyRaw(static_cast<uint32_t>(m_curve.back().second));
		};

		const uint32_t cpu = evaluate(m_snapshot.fan1Temp);
		const uint32_t gpu = evaluate(m_snapshot.fan2Temp);
		const uint32_t packed = cpu | (gpu << 8) | (gpu << 16);

		// Gated writes: the EC only needs the new level when it actually moved.
		if (cpu != (m_lastWrittenDuty & 0xFFu) || gpu != ((m_lastWrittenDuty >> 8) & 0xFFu))
		{
			bool ok = false;
			ExecSetU32(L"SetFanDuty", packed, ok);
			if (ok)
			{
				m_lastWrittenDuty = packed;
			}
		}
	}

	void Monitor::MaintainMaxFan()
	{
		// Max mode: the EC can re-assert auto on thermal events; re-assert the
		// 100% duty when the echo drops. Gated to every ~3 s.
		if (!m_maxWritten || !m_snapshot.valid)
		{
			return;
		}

		const unsigned long now = GetTickCount();
		if (now - m_lastMaxCheckTick < 3000)
		{
			return;
		}

		m_lastMaxCheckTick = now;
		if (m_snapshot.fan1Duty < 0xF0u || m_snapshot.fan2Duty < 0xF0u)
		{
			bool ok = false;
			ExecSetU32(L"SetFanDuty", 0xFFFFFFu, ok);
		}
	}

	void Monitor::HandleCommands()
	{
		WIN32_FILE_ATTRIBUTE_DATA attributes{};
		if (!GetFileAttributesExW(m_cmdPath.c_str(), GetFileExInfoStandard, &attributes))
		{
			return;
		}

		if (m_cmdStampValid && CompareFileTime(&attributes.ftLastWriteTime, &m_lastCmdStamp) == 0)
		{
			return;
		}

		m_lastCmdStamp = attributes.ftLastWriteTime;
		m_cmdStampValid = true;

		const unsigned long generation = GetPrivateProfileIntW(L"Command", L"Generation", 0, m_cmdPath.c_str());
		if (generation == 0 || generation == m_lastAckGeneration)
		{
			return;
		}

		std::wstring detail = L"ok";
		const std::wstring action = HardwareTrim(HardwareReadIni(m_cmdPath.c_str(), L"Command", L"Action", L""));

		if (action == L"configure")
		{
			const std::wstring modeText = HardwareTrim(HardwareReadIni(m_cmdPath.c_str(), L"Command", L"FanMode", L"auto"));
			const int mode = modeText == L"max" ? 1 : modeText == L"custom" ? 2 : modeText == L"iqst" ? 3 : 0;
			m_curveEnabled = GetPrivateProfileIntW(L"Command", L"CurveEnabled", 0, m_cmdPath.c_str()) != 0;

			m_curve.clear();
			const std::wstring csv = HardwareTrim(HardwareReadIni(m_cmdPath.c_str(), L"Command", L"Curve", L""));
			size_t start = 0;
			while (start <= csv.size())
			{
				const size_t comma = csv.find_first_of(L";,", start);
				const std::wstring token = HardwareTrim(csv.substr(start,
					comma == std::wstring::npos ? std::wstring::npos : comma - start));
				const size_t colon = token.find(L':');
				if (colon != std::wstring::npos)
				{
					const int temp = _wtoi(token.substr(0, colon).c_str());
					const int duty = _wtoi(token.substr(colon + 1).c_str());
					if (temp > 0 && duty >= 0 && duty <= 100)
					{
						m_curve.push_back({ temp, duty });
					}
				}

				if (comma == std::wstring::npos)
				{
					break;
				}

				start = comma + 1;
			}

			std::sort(m_curve.begin(), m_curve.end(),
				[](const auto& a, const auto& b) { return a.first < b.first; });

			if (mode != m_fanMode)
			{
				m_fanMode = mode;
				m_maxWritten = false;
				m_lastWrittenDuty = 0;

				// Keep the EC fan-mode byte and its AppSettings persistence in
				// sync with the stock app on every transition (0 auto, 1 max,
				// 6 custom, 9 IQST). Without this the EC stayed in whatever
				// mode it booted with (e.g. AppSettings 9 = IQST) while the
				// helper thought it was in auto.
				const int stockMode = m_fanMode == 1 ? 1 : m_fanMode == 2 ? 6 : m_fanMode == 3 ? 9 : 0;

				if (m_fanMode == 3)
				{
					// Custom/max leave the EC latched on the last SetFanDuty
					// write; verified live: DCHU mode 9 alone keeps that duty
					// for 20+ s. Release the latch to EC control first (the
					// same WMI auto call the auto path uses), then latch the
					// stock IQST mode byte so the EC's IQST algorithm runs.
					bool releaseOk = false;
					ExecSetU32(L"SetFanAutoDuty", 0x3u, releaseOk);
					const bool ecOk = ApplyEcFanMode(stockMode);
					detail = ecOk && releaseOk ? L"fan iqst"
						: !ecOk ? L"fan iqst FAILED (ec mode)"
						: L"fan iqst FAILED (duty release)";
				}
				else
				{
					const bool ecOk = ApplyEcFanMode(stockMode);
					const std::wstring ecSuffix = ecOk ? L"" : L" (ec mode FAILED)";

					if (m_fanMode == 0)
					{
						bool ok = false;
						ExecSetU32(L"SetFanAutoDuty", 0x3u, ok);
						detail = std::wstring(ok ? L"fan auto restored" : L"fan auto FAILED") + ecSuffix;
					}
					else if (m_fanMode == 1)
					{
						bool ok = false;
						ExecSetU32(L"SetFanDuty", 0xFFFFFFu, ok);
						m_maxWritten = ok;
						detail = std::wstring(ok ? L"fan max" : L"fan max FAILED") + ecSuffix;
					}
					else
					{
						detail = std::wstring(L"fan custom curve active") + ecSuffix;
					}
				}
			}

			printf("[ClevoKb] hardware: fan mode=%d curve=%d points=%zu\n",
				m_fanMode, m_curveEnabled ? 1 : 0, m_curve.size());

			const int increment = GetPrivateProfileIntW(L"Command", L"Increment", -1, m_cmdPath.c_str());
			if (increment >= 0 && increment <= 100)
			{
				std::wstring offsetDetail;
				ApplyFanOffset(increment, offsetDetail);
				if (!offsetDetail.empty())
				{
					if (!detail.empty())
					{
						detail += L"; ";
					}

					detail += offsetDetail;
				}
			}
		}
		else if (action == L"setprofile")
		{
			const int mode = GetPrivateProfileIntW(L"Command", L"Profile", -1, m_cmdPath.c_str());
			const int dgpu = GetPrivateProfileIntW(L"Command", L"Dgpu", -1, m_cmdPath.c_str());
			if (mode >= 0 && mode <= 4)
			{
				bool ok = false;
				ExecSetU32(L"SystemControlFunction", 0x19000000u | static_cast<uint32_t>(mode), ok);
				if (ok && m_writeAppSettings)
				{
					const UINT8 persist = static_cast<UINT8>(mode);
					m_writeAppSettings(1, 1, 1, &persist);
				}

				bool dgpuOk = true;
				if (dgpu == 0 || dgpu == 1)
				{
					dgpuOk = ExecuteDgpu(dgpu == 1);
				}

				detail = ok ? (dgpu == 0 || dgpu == 1
					? (dgpuOk ? L"profile + dGPU applied" : L"profile applied, dGPU FAILED")
					: L"profile applied")
					: L"profile FAILED";
				printf("[ClevoKb] hardware: profile %d applied=%d dgpu=%d dgpuOk=%d\n",
					mode, ok ? 1 : 0, dgpu, dgpuOk ? 1 : 0);
			}
			else
			{
				detail = L"profile out of range";
			}
		}
		else if (action == L"setcharge")
		{
			const int enableFlag = GetPrivateProfileIntW(L"Command", L"Enabled", 1, m_cmdPath.c_str());
			int start = GetPrivateProfileIntW(L"Command", L"Start", 70, m_cmdPath.c_str());
			int end = GetPrivateProfileIntW(L"Command", L"End", 80, m_cmdPath.c_str());

			// Firmware-allowed values (Flexicharger snapping, per TUXEDO's table
			// and confirmed by readback here).
			static const int allowedStart[] = { 40, 50, 60, 70, 80, 95 };
			static const int allowedEnd[] = { 60, 70, 80, 90, 100 };
			int bestS = allowedStart[0];
			int bestE = allowedEnd[0];
			for (const int candidate : allowedStart)
			{
				if (abs(candidate - start) <= abs(bestS - start))
				{
					bestS = candidate;
				}
			}

			for (const int candidate : allowedEnd)
			{
				if (abs(candidate - end) <= abs(bestE - end))
				{
					bestE = candidate;
				}
			}

			bool ok = false;
			// Thresholds first (sub-command 0x06), then the on/off flag
			// (sub-command 0x05) - "Maximum" mode disables the limiter.
			const unsigned long long thresholds = (0x06ull << 24)
				| static_cast<unsigned long long>(bestS)
				| (static_cast<unsigned long long>(bestE) << 8);
			ExecSetU64(L"TalkECTime", thresholds, ok);
			bool okEnable = ok;
			if (ok)
			{
				ExecSetU64(L"TalkECTime", (0x05ull << 24) | static_cast<unsigned long long>(enableFlag ? 1 : 0), okEnable);
			}

			if (ok && okEnable)
			{
				Sleep(300);
				// Readback layout (probe-verified): b0 = status bit, b1 = start %,
				// b2 = stop %. Compare per byte - the old packed-word check could
				// never match and always reported FAILED.
				const uint32_t readback = ExecGet(L"GetChargingStatus", ok);
				const uint32_t status = readback & 0x1u;
				const uint32_t start = (readback >> 8) & 0xFFu;
				const uint32_t end = (readback >> 16) & 0xFFu;
				const bool verified = status == static_cast<uint32_t>(enableFlag ? 1 : 0)
					&& start == static_cast<uint32_t>(bestS)
					&& end == static_cast<uint32_t>(bestE);
				detail = verified ? L"charge limit applied" : L"charge limit write rejected";
			}
			else
			{
				detail = L"charge limit FAILED";
			}

			printf("[ClevoKb] hardware: charge enable=%d %d/%d -> %ls\n", enableFlag, bestS, bestE, detail.c_str());
		}
		else if (action == L"setgc6")
		{
			const int enabled = GetPrivateProfileIntW(L"Command", L"Enabled", 1, m_cmdPath.c_str());
			const bool ok = WriteGc6Flag(enabled != 0);
			detail = ok ? (enabled ? L"gc6 on" : L"gc6 off") : L"gc6 FAILED";
			printf("[ClevoKb] hardware: gc6 %d applied=%d\n", enabled, ok ? 1 : 0);
		}
		else if (action == L"setdgpu")
		{
			const int enabled = GetPrivateProfileIntW(L"Command", L"Enabled", 1, m_cmdPath.c_str());
			const bool ok = ExecuteDgpu(enabled != 0);
			detail = ok ? (enabled ? L"dGPU restored" : L"dGPU powered off") : L"dGPU FAILED";
			printf("[ClevoKb] hardware: setdgpu %d applied=%d\n", enabled, ok ? 1 : 0);
		}
		else if (action == L"setkeysettings")
		{
			// CC40 keyboard settings block: -1 leaves that byte as read.
			const int fnLock = GetPrivateProfileIntW(L"Command", L"FnLock", -1, m_cmdPath.c_str());
			const int winKeyLock = GetPrivateProfileIntW(L"Command", L"WinKeyLock", -1, m_cmdPath.c_str());
			const int swapWinFn = GetPrivateProfileIntW(L"Command", L"SwapWinFn", -1, m_cmdPath.c_str());
			ApplyKeyboardSettings(fnLock, winKeyLock, swapWinFn, detail);
		}
		else if (action == L"settouchpad")
		{
			const int enabled = GetPrivateProfileIntW(L"Command", L"Enabled", 0, m_cmdPath.c_str());
			ApplyTouchpad(enabled != 0, detail);
		}
		else if (action == L"setcamera")
		{
			const int enabled = GetPrivateProfileIntW(L"Command", L"Enabled", 0, m_cmdPath.c_str());
			ApplyCamera(enabled != 0, detail);
		}
		else if (action == L"setairplane")
		{
			const int enabled = GetPrivateProfileIntW(L"Command", L"Enabled", 0, m_cmdPath.c_str());
			ApplyAirplane(enabled != 0, detail);
		}
		else if (action == L"setbooteffect")
		{
			const int enabled = GetPrivateProfileIntW(L"Command", L"Enabled", 0, m_cmdPath.c_str());
			ApplyOverrideBootEffect(enabled != 0, detail);
		}
		else if (action == L"setsleeptimer")
		{
			const int enabled = GetPrivateProfileIntW(L"Command", L"Enabled", 0, m_cmdPath.c_str());
			const int seconds = GetPrivateProfileIntW(L"Command", L"Seconds", 30, m_cmdPath.c_str());
			ApplySleepTimer(enabled != 0, seconds, detail);
		}
		else if (action == L"setflexikey")
		{
			// Flexikey enable bits: -1 leaves that byte untouched.
			const int kb = GetPrivateProfileIntW(L"Command", L"Kb", -1, m_cmdPath.c_str());
			const int mouse = GetPrivateProfileIntW(L"Command", L"Mouse", -1, m_cmdPath.c_str());
			ApplyFlexikey(kb, mouse, detail);
		}
		else if (action == L"setbacklight")
		{
			const std::wstring op = HardwareLower(HardwareTrim(
				HardwareReadIni(m_cmdPath.c_str(), L"Command", L"Op", L"toggle")));
			const int level = GetPrivateProfileIntW(L"Command", L"Level", -1, m_cmdPath.c_str());
			const int status = GetPrivateProfileIntW(L"Command", L"Status", -1, m_cmdPath.c_str());
			ApplyBacklight(op, level, status, detail);
		}
		else
		{
			detail = L"unknown action";
		}

		m_lastAckGeneration = generation;
		m_lastAckDetail = detail;
		HwLog((std::wstring(L"ack gen=") + std::to_wstring(generation) + L" " + detail).c_str());
		Poll();
		WriteTelemetry(detail.c_str());
	}

	void Monitor::HwLog(const wchar_t* text)
	{
		LogLine(text);
	}

	void Monitor::Tick()
	{
		if (!m_started)
		{
			return;
		}

		HandleCommands();

		const unsigned long now = GetTickCount();
		if (now - m_lastPollTick >= 1000)
		{
			m_lastPollTick = now;
			if (m_ready)
			{
				Poll();
				RunCurve();
				MaintainMaxFan();
				WriteTelemetry(nullptr);
			}
		}
	}

	void Monitor::WriteTelemetry(const wchar_t* ackDetail)
	{
		if (ackDetail != nullptr)
		{
			m_lastAckDetail = ackDetail;
		}

		char body[1200] = {};
		sprintf_s(body,
			"[Hardware]\r\nDevice=%ls\r\nElevated=%d\r\nValid=%d\r\nTick=%llu\r\n"
			"Fan1Duty=%u\r\nFan1Temp=%d\r\nFan2Duty=%u\r\nFan2Temp=%d\r\n"
			"Rpm1=%u\r\nRpm2=%u\r\nProfile=%d\r\n"
			"ChargeStatus=%d\r\nChargeStart=%d\r\nChargeEnd=%d\r\nGc6=%d\r\n"
			"FanOffset=%d\r\n"
			"FnLock=%d\r\nWinKeyLock=%d\r\nSwapWinFn=%d\r\nTouchpad=%d\r\nCamera=%d\r\nAirplane=%d\r\n"
			"OverrideBootEffect=%d\r\nSleepTimerEnabled=%d\r\nSleepTimerSeconds=%d\r\nBootEffectSupported=%d\r\n"
			"FlexikeyKb=%d\r\nFlexikeyMouse=%d\r\n"
			"BacklightStatus=%d\r\nBacklightLevel=%d\r\nBacklightDuty=%d\r\nBacklightGet=%d\r\n"
			"FanMode=%d\r\nCurveEnabled=%d\r\nEcFanMode=%d\r\n"
			"[Last]\r\nGeneration=%lu\r\nDetail=%ls\r\n",
			m_ready ? (m_snapshot.valid ? L"wmi" : L"wmi-denied") : L"none",
			m_elevated ? 1 : 0, m_snapshot.valid ? 1 : 0,
			static_cast<unsigned long long>(m_snapshot.tick),
			m_snapshot.fan1Duty, m_snapshot.fan1Temp,
			m_snapshot.fan2Duty, m_snapshot.fan2Temp,
			m_snapshot.rpm1, m_snapshot.rpm2, m_snapshot.profile,
			m_snapshot.chargeStatus, m_snapshot.chargeStart, m_snapshot.chargeEnd,
			m_snapshot.gc6Flag, m_snapshot.fanOffset,
			m_snapshot.fnLock, m_snapshot.winKeyLock, m_snapshot.swapWinFn,
			m_snapshot.touchpad, m_snapshot.camera, m_snapshot.airplane,
			m_snapshot.overrideBootEffect, m_snapshot.sleepTimerEnabled,
			m_snapshot.sleepTimerSeconds, m_snapshot.bootEffectSupported,
			m_snapshot.flexikeyKb, m_snapshot.flexikeyMouse,
			m_snapshot.backlightStatus, m_snapshot.backlightLevel, m_snapshot.backlightDuty, m_backlightGetRaw,
			m_fanMode, m_curveEnabled ? 1 : 0, m_snapshot.ecFanMode,
			m_lastAckGeneration, m_lastAckDetail.c_str());

		if (ackDetail != nullptr)
		{
			char ack[160] = {};
			sprintf_s(ack, "[Ack]\r\nGeneration=%lu\r\nDetail=%ls\r\n", m_lastAckGeneration, ackDetail);
			strcat_s(body, ack);
		}

		HANDLE file = CreateFileW(m_telemetryPath.c_str(), GENERIC_WRITE, FILE_SHARE_READ,
			nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_TEMPORARY, nullptr);
		if (IS_HANDLE_VALID(file))
		{
			DWORD written = 0;
			WriteFile(file, body, static_cast<DWORD>(strlen(body)), &written, nullptr);
			CloseHandle(file);
		}
	}

	void Monitor::Shutdown()
	{
		// Returning to auto on exit keeps the EC in its default behaviour:
		// stock mode byte 0 (also covers IQST, which otherwise stays latched
		// in the EC) plus the WMI auto duty restore.
		if (m_fanMode != 0 && m_setDchuData)
		{
			ApplyEcFanMode(0);
		}

		if (m_ready && m_fanMode != 0)
		{
			bool ok = false;
			ExecSetU32(L"SetFanAutoDuty", 0x3u, ok);
		}

		m_instance = ScopedComPtr<IWbemClassObject>();
		m_service = nullptr;
		m_ready = false;
	}
}
