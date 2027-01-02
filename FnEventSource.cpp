#include "stdafx.h"
#include "FnEventSource.h"
#include "HardwareMonitor.h"

#include <tlhelp32.h>
#include <cfgmgr32.h>

#pragma comment(lib, "cfgmgr32.lib")

namespace
{
	// Verified AcpiBridge device interface (spec-events.md §2.2 / §3.2).
	constexpr wchar_t kDevicePath[] = L"\\\\?\\ACPI#CLV0001#1#{86994c74-ad43-4812-b7e7-0c420b5c5fd7}";
	constexpr wchar_t kPipeName[] = L"\\\\.\\pipe\\ClevoKbFnEvents";
	constexpr DWORD kIoctlWaitEvent = 0x322404;   // ACPIBIOS_WAIT_EVENT (8-byte HANDLE)
	constexpr DWORD kIoctlGetNotify = 0x322408;   // ACPIBIOS_GET_NOTIFY_VALUE (4-byte DWORD)
	constexpr ULONGLONG kOwnershipPollMs = 2000;
	constexpr ULONGLONG kLogRotateBytes = 64 * 1024;
	constexpr int kAcquireChecks = 2;             // >= 2 consecutive checks (4 s) before Owned

	std::wstring FnStateDirectory()
	{
		wchar_t localAppData[MAX_PATH] = {};
		const DWORD len = GetEnvironmentVariableW(L"LOCALAPPDATA", localAppData, MAX_PATH);
		if (len == 0 || len >= MAX_PATH)
		{
			return L".";
		}

		return std::wstring(localAppData) + L"\\ClevoKb";
	}

	// Device interface presence (CM list, no IOCTL, no CreateFileW).
	bool IsDeviceInterfacePresent()
	{
		GUID guid = { 0x86994c74, 0xad43, 0x4812, { 0xb7, 0xe7, 0x0c, 0x42, 0x0b, 0x5c, 0x5f, 0xd7 } };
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

		return paths[0] != L'\0';
	}

	// Passive condition 1: CCDCHUService exists and is Running or Start-Pending.
	bool ServiceExistsAndActive(const wchar_t* name)
	{
		SC_HANDLE scm = OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT);
		if (scm == nullptr)
		{
			return false;
		}

		bool active = false;
		SC_HANDLE service = OpenServiceW(scm, name, SERVICE_QUERY_STATUS);
		if (service != nullptr)
		{
			SERVICE_STATUS_PROCESS status{};
			DWORD needed = 0;
			if (QueryServiceStatusEx(service, SC_STATUS_PROCESS_INFO,
				reinterpret_cast<LPBYTE>(&status), sizeof(status), &needed))
			{
				active = status.dwCurrentState == SERVICE_RUNNING
					|| status.dwCurrentState == SERVICE_START_PENDING;
			}

			CloseServiceHandle(service);
		}

		CloseServiceHandle(scm);
		return active;
	}

	// Passive condition 2: any FnKey process exists (any session).
	bool AnyFnKeyProcess()
	{
		HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
		if (!IS_HANDLE_VALID(snapshot))
		{
			return false;
		}

		bool found = false;
		PROCESSENTRY32W entry{};
		entry.dwSize = sizeof(entry);
		if (Process32FirstW(snapshot, &entry))
		{
			do
			{
				if (_wcsicmp(entry.szExeFile, L"FnKey.exe") == 0 || _wcsicmp(entry.szExeFile, L"FnKey") == 0)
				{
					found = true;
					break;
				}
			} while (Process32NextW(snapshot, &entry));
		}

		CloseHandle(snapshot);
		return found;
	}

	// Passive condition 3: ReadAppSettings(1,12,1)[0] == 1 (DCHUService's
	// Arg001-by-send flag; also set by FnKey's own fallback listener while the
	// service is down). Returns -1 when the read itself failed.
	int ReadArg001SendFlag()
	{
		using T_ReadAppSettings = DWORD(__stdcall*)(DWORD, DWORD, DWORD, UINT8*);
		HMODULE dll = GetModuleHandleW(L"InsydeDCHU.dll");
		if (dll == nullptr)
		{
			dll = LoadLibraryW(L"InsydeDCHU.dll");
		}

		if (dll == nullptr)
		{
			return -1;
		}

		const auto read = reinterpret_cast<T_ReadAppSettings>(GetProcAddress(dll, "ReadAppSettings"));
		if (read == nullptr)
		{
			return -1;
		}

		UINT8 value = 0;
		if (read(1, 12, 1, &value) == 0)
		{
			return -1;
		}

		return value == 1 ? 1 : 0;
	}
}

FnEventSource& FnEventSource::Instance()
{
	static FnEventSource s_instance;
	return s_instance;
}

const wchar_t* FnEventSource::StateName(State state)
{
	switch (state)
	{
	case State::Passive: return L"Passive";
	case State::Owned: return L"Owned";
	case State::Unavailable: return L"Unavailable";
	default: return L"Unknown";
	}
}

void FnEventSource::Start()
{
	if (m_started)
	{
		return;
	}

	m_started = true;
	const std::wstring dir = FnStateDirectory();
	CreateDirectoryW(dir.c_str(), nullptr);
	m_logPath = dir + L"\\fn-events.log";
	m_statePath = dir + L"\\fn-engine.ini";
	m_simPath = dir + L"\\fn-sim.ini";
	DeleteFileW(m_simPath.c_str());
	m_simStampValid = false;

	// Fresh fallback log per helper run (the app tails it from EOF).
	HANDLE log = CreateFileW(m_logPath.c_str(), GENERIC_WRITE,
		FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
		CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
	if (IS_HANDLE_VALID(log))
	{
		CloseHandle(log);
	}

	m_stopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
	m_pipeStop.store(false);
	m_pipeThread = std::thread(&FnEventSource::PipeThreadMain, this);

	Hardware::LogLine(L"fnevent: source starting (2 s ownership poll; 2 consecutive checks before Owned)");
	EvaluateOwnership();
	WriteStateFile();
}

void FnEventSource::Tick()
{
	if (!m_started)
	{
		return;
	}

	PollSimFile();

	const ULONGLONG now = GetTickCount64();
	if (now >= m_nextCheck)
	{
		m_nextCheck = now + kOwnershipPollMs;
		EvaluateOwnership();
	}

	if (m_state == State::Owned && IS_HANDLE_VALID(m_device) && m_event != nullptr)
	{
		// Short wait slice: the main helper loop keeps servicing commands and
		// the state file. The value is only read when the driver signalled the
		// event - 0x322408 returns the LAST notify value, so a timeout must
		// never re-publish it (stock DCHUService waits INFINITE for the same
		// reason).
		const DWORD wait = WaitForSingleObject(m_event, 10);
		if (wait == WAIT_OBJECT_0)
		{
			ResetEvent(m_event);
			unsigned long long value = 0;
			DWORD returned = 0;
			if (DeviceIoControl(m_device, kIoctlGetNotify, nullptr, 0, &value,
				static_cast<DWORD>(sizeof(value)), &returned, nullptr) && returned >= 4)
			{
				Publish(static_cast<unsigned long>(value & 0xFFFFFFFFull), true);
			}
			else
			{
				Hardware::LogLine((L"fnevent: 0x322408 failed err=" + std::to_wstring(GetLastError())).c_str());
			}
		}
	}
}

void FnEventSource::Stop()
{
	if (!m_started)
	{
		return;
	}

	Release();
	m_pipeStop.store(true);
	if (m_stopEvent != nullptr)
	{
		SetEvent(m_stopEvent);
	}

	if (m_pipeThread.joinable())
	{
		m_pipeThread.join();
	}

	if (m_stopEvent != nullptr)
	{
		CloseHandle(m_stopEvent);
		m_stopEvent = nullptr;
	}

	m_clientConnected.store(false);
	m_started = false;
	Hardware::LogLine(L"fnevent: source stopped");
}

void FnEventSource::EvaluateOwnership()
{
	if (!IsDeviceInterfacePresent())
	{
		m_quietChecks = 0;
		Release();
		SetState(State::Unavailable, L"ACPI\\CLV0001 interface absent");
		return;
	}

	// Passive: the stock stack owns the single AcpiBridge event slot.
	std::wstring reason;
	bool passive = false;
	if (ServiceExistsAndActive(L"CCDCHUService"))
	{
		passive = true;
		reason = L"CCDCHUService Running/Start-Pending";
	}
	else if (AnyFnKeyProcess())
	{
		passive = true;
		reason = L"FnKey process present";
	}
	else if (ReadArg001SendFlag() == 1)
	{
		passive = true;
		reason = L"AppSettings(1,12)=1";
	}

	if (passive)
	{
		m_quietChecks = 0;
		Release();
		SetState(State::Passive, reason);
		return;
	}

	if (m_state == State::Owned)
	{
		return; // already armed and still the only reader
	}

	// Hysteresis: the stock stack must stay absent for 2 consecutive checks.
	m_quietChecks++;
	if (m_quietChecks < kAcquireChecks)
	{
		SetState(State::Passive, L"stock absent, waiting for 2 consecutive checks (1/2)");
		return;
	}

	if (Acquire())
	{
		SetState(State::Owned, L"armed 0x322404 on ACPI#CLV0001#1");
	}
	else
	{
		m_quietChecks = 0;
		SetState(State::Unavailable, L"device open/arm failed");
	}
}

// DEBUG ONLY: watches %LOCALAPPDATA%\ClevoKb\fn-sim.ini written by
// "KBInsydeColours.exe fnsim <value>" and injects the value into the normal
// publish path. Separate from hardware-cmd.ini so the app's command
// generations/acks are never disturbed; never touches the device or OutLog.
void FnEventSource::PollSimFile()
{
	if (m_simPath.empty())
	{
		return;
	}

	WIN32_FILE_ATTRIBUTE_DATA attributes{};
	if (!GetFileAttributesExW(m_simPath.c_str(), GetFileExInfoStandard, &attributes))
	{
		return;
	}

	const long long size = (static_cast<long long>(attributes.nFileSizeHigh) << 32) | attributes.nFileSizeLow;
	if (m_simStampValid
		&& attributes.ftLastWriteTime.dwLowDateTime == m_simStamp.dwLowDateTime
		&& attributes.ftLastWriteTime.dwHighDateTime == m_simStamp.dwHighDateTime
		&& size == m_simSize)
	{
		return;
	}

	m_simStamp = attributes.ftLastWriteTime;
	m_simSize = size;
	m_simStampValid = true;

	const int value = GetPrivateProfileIntW(L"Sim", L"Value", -1, m_simPath.c_str());
	if (value >= 0)
	{
		InjectForTest(static_cast<unsigned long>(value));
	}
}

bool FnEventSource::Acquire()
{
	HANDLE device = CreateFileW(kDevicePath, GENERIC_READ | GENERIC_WRITE,
		FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, 0, nullptr);
	if (!IS_HANDLE_VALID(device))
	{
		Hardware::LogLine((L"fnevent: CreateFileW failed err=" + std::to_wstring(GetLastError())).c_str());
		return false;
	}

	HANDLE event = CreateEventW(nullptr, TRUE, FALSE, nullptr);
	if (event == nullptr)
	{
		Hardware::LogLine((L"fnevent: CreateEventW failed err=" + std::to_wstring(GetLastError())).c_str());
		CloseHandle(device);
		return false;
	}

	// 8-byte ACPI_HSA_WAIT_EVENT: the manual-reset event HANDLE value.
	HANDLE inHandle = event;
	DWORD returned = 0;
	const BOOL ok = DeviceIoControl(device, kIoctlWaitEvent, &inHandle,
		static_cast<DWORD>(sizeof(inHandle)), nullptr, 0, &returned, nullptr);
	if (!ok)
	{
		Hardware::LogLine((L"fnevent: 0x322404 failed err=" + std::to_wstring(GetLastError())).c_str());
		CloseHandle(event);
		CloseHandle(device);
		return false;
	}

	m_device = device;
	m_event = event;
	return true;
}

void FnEventSource::Release()
{
	// CloseHandle is enough to release: the next 0x322404 (the stock reader on
	// its startup, or ours on the next Owned transition) overwrites the slot.
	if (IS_HANDLE_VALID(m_device))
	{
		CloseHandle(m_device);
		m_device = INVALID_HANDLE_VALUE;
	}

	if (m_event != nullptr)
	{
		CloseHandle(m_event);
		m_event = nullptr;
	}
}

void FnEventSource::SetState(State next, const std::wstring& reason)
{
	if (next == m_state)
	{
		return;
	}

	const State previous = m_state;
	m_state = next;
	Hardware::LogLine((std::wstring(L"fnevent: state ") + StateName(previous) + L" -> "
		+ StateName(next) + L" (" + reason + L")").c_str());
	WriteStateFile();
}

void FnEventSource::Publish(unsigned long value, bool fromDevice)
{
	const ULONGLONG tick = GetTickCount64();
	m_lastValue = value;
	m_lastValueTick = tick;

	const std::string line = std::to_string(tick) + "\t" + std::to_string(value);
	AppendLog(line);
	if (m_clientConnected.load())
	{
		PushQueue(line + "\n");
	}

	WriteStateFile();

	if (fromDevice)
	{
		Hardware::LogLine((L"fnevent: notify value=" + std::to_wstring(value)
			+ L" (code=" + std::to_wstring(value & 0xFF)
			+ L" param=" + std::to_wstring(value >> 8) + L")").c_str());
	}
}

void FnEventSource::InjectForTest(unsigned long value)
{
	Hardware::LogLine((L"fnevent: DEBUG fnsim value=" + std::to_wstring(value)
		+ L" (test injection; device/OutLog untouched)").c_str());
	Publish(value, false);
}

void FnEventSource::AppendLog(const std::string& line)
{
	WIN32_FILE_ATTRIBUTE_DATA attributes{};
	if (GetFileAttributesExW(m_logPath.c_str(), GetFileExInfoStandard, &attributes))
	{
		const ULONGLONG size = (static_cast<ULONGLONG>(attributes.nFileSizeHigh) << 32) | attributes.nFileSizeLow;
		if (size >= kLogRotateBytes)
		{
			const std::wstring old = m_logPath + L".old";
			MoveFileExW(m_logPath.c_str(), old.c_str(), MOVEFILE_REPLACE_EXISTING);
		}
	}

	HANDLE file = CreateFileW(m_logPath.c_str(), FILE_APPEND_DATA,
		FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
		OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
	if (IS_HANDLE_VALID(file))
	{
		const std::string text = line + "\r\n";
		DWORD written = 0;
		WriteFile(file, text.data(), static_cast<DWORD>(text.size()), &written, nullptr);
		CloseHandle(file);
	}
}

void FnEventSource::WriteStateFile()
{
	if (m_statePath.empty())
	{
		return;
	}

	char body[256] = {};
	const int length = sprintf_s(body,
		"[FnEngine]\r\nState=%ls\r\nValue=%lu\r\nTick=%llu\r\nUpdated=%llu\r\n",
		StateName(m_state), m_lastValue,
		static_cast<unsigned long long>(m_lastValueTick),
		static_cast<unsigned long long>(GetTickCount64()));
	const std::wstring temp = m_statePath + L".tmp";
	HANDLE file = CreateFileW(temp.c_str(), GENERIC_WRITE, FILE_SHARE_READ, nullptr,
		CREATE_ALWAYS, FILE_ATTRIBUTE_TEMPORARY, nullptr);
	if (IS_HANDLE_VALID(file))
	{
		DWORD written = 0;
		WriteFile(file, body, static_cast<DWORD>(length), &written, nullptr);
		CloseHandle(file);
		MoveFileExW(temp.c_str(), m_statePath.c_str(), MOVEFILE_REPLACE_EXISTING);
	}
}

void FnEventSource::PushQueue(const std::string& line)
{
	std::lock_guard<std::mutex> lock(m_queueMutex);
	if (m_queue.size() >= 64)
	{
		m_queue.pop_front();
	}

	m_queue.push_back(line);
}

bool FnEventSource::PopQueue(std::string& line)
{
	std::lock_guard<std::mutex> lock(m_queueMutex);
	if (m_queue.empty())
	{
		return false;
	}

	line = std::move(m_queue.front());
	m_queue.pop_front();
	return true;
}

void FnEventSource::ClearQueue()
{
	std::lock_guard<std::mutex> lock(m_queueMutex);
	m_queue.clear();
}

void FnEventSource::PipeThreadMain()
{
	while (!m_pipeStop.load())
	{
		HANDLE pipe = CreateNamedPipeW(kPipeName,
			PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED,
			PIPE_TYPE_MESSAGE | PIPE_READMODE_MESSAGE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS,
			4, 4096, 4096, 0, nullptr);
		if (!IS_HANDLE_VALID(pipe))
		{
			WaitForSingleObject(m_stopEvent, 250);
			continue;
		}

		HANDLE connectEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
		OVERLAPPED overlapped{};
		overlapped.hEvent = connectEvent;
		BOOL connected = ConnectNamedPipe(pipe, &overlapped);
		if (!connected)
		{
			const DWORD error = GetLastError();
			if (error == ERROR_IO_PENDING)
			{
				HANDLE waits[2] = { m_stopEvent, connectEvent };
				const DWORD wait = WaitForMultipleObjects(2, waits, FALSE, INFINITE);
				if (wait == WAIT_OBJECT_0)
				{
					CancelIoEx(pipe, &overlapped);
					CloseHandle(connectEvent);
					CloseHandle(pipe);
					break;
				}

				DWORD ignored = 0;
				connected = GetOverlappedResult(pipe, &overlapped, &ignored, FALSE) != FALSE;
			}
			else if (error == ERROR_PIPE_CONNECTED)
			{
				connected = TRUE;
			}
		}

		if (connectEvent != nullptr)
		{
			CloseHandle(connectEvent);
		}

		if (!connected)
		{
			CloseHandle(pipe);
			WaitForSingleObject(m_stopEvent, 200);
			continue;
		}

		// New client: drop anything queued while nobody was reading (those
		// events are in fn-events.log, which the app tails while disconnected).
		ClearQueue();
		m_clientConnected.store(true);
		while (!m_pipeStop.load())
		{
			std::string line;
			if (PopQueue(line))
			{
				DWORD written = 0;
				if (!WriteFile(pipe, line.data(), static_cast<DWORD>(line.size()), &written, nullptr))
				{
					break;
				}
			}
			else
			{
				WaitForSingleObject(m_stopEvent, 10);
			}
		}

		m_clientConnected.store(false);
		ClearQueue();
		DisconnectNamedPipe(pipe);
		CloseHandle(pipe);
	}
}
