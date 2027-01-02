#include "stdafx.h"
#include "StockBlock.h"
#include "HardwareMonitor.h"

#include <tlhelp32.h>

namespace
{
	constexpr ULONGLONG kPollMs = 250;
	constexpr ULONGLONG kHeartbeatMs = 2000;
	constexpr size_t kMaxLoggedPath = 220;

	struct WatchdogState
	{
		bool started = false;
		bool active = false;
		bool recordPresent = false;
		ULONGLONG nextPoll = 0;
		ULONGLONG lastHeartbeat = 0;
		unsigned long long kills = 0;
		std::wstring lastKillName;
		ULONGLONG lastKillTick = 0;
		std::wstring recordPath;
		std::wstring statePath;
		std::vector<std::wstring> prefixes;
	};

	WatchdogState g_state;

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

	std::wstring ToLower(std::wstring value)
	{
		std::transform(value.begin(), value.end(), value.begin(), ::towlower);
		return value;
	}

	std::wstring BaseName(const std::wstring& path)
	{
		const size_t pos = path.find_last_of(L"\\/");
		return pos == std::wstring::npos ? path : path.substr(pos + 1);
	}

	std::wstring ClampForLog(const std::wstring& value, size_t maxChars)
	{
		if (value.size() <= maxChars)
		{
			return value;
		}

		return value.substr(0, maxChars) + L"...";
	}

	bool IsExcludedExe(const std::wstring& exeName)
	{
		return _wcsicmp(exeName.c_str(), L"PackagedCocoa.exe") == 0
			|| _wcsicmp(exeName.c_str(), L"KBInsydeColours.exe") == 0
			|| _wcsicmp(exeName.c_str(), L"GpuWorker.exe") == 0;
	}

	// Stock stack roots: every CLEVOCO.* MSIX package (version-independent
	// prefix "CLEVOCO.") and the ControlCenter support folder. Built from the
	// environment so a different system drive still matches.
	std::vector<std::wstring> BuildStockPrefixes()
	{
		wchar_t programFiles[MAX_PATH] = {};
		if (GetEnvironmentVariableW(L"ProgramFiles", programFiles, MAX_PATH) == 0)
		{
			wcscpy_s(programFiles, L"C:\\Program Files");
		}

		wchar_t programFilesX86[MAX_PATH] = {};
		if (GetEnvironmentVariableW(L"ProgramFiles(x86)", programFilesX86, MAX_PATH) == 0)
		{
			wcscpy_s(programFilesX86, L"C:\\Program Files (x86)");
		}

		std::vector<std::wstring> prefixes;
		prefixes.push_back(ToLower(std::wstring(programFiles) + L"\\WindowsApps\\CLEVOCO."));
		prefixes.push_back(ToLower(std::wstring(programFilesX86) + L"\\ControlCenter\\"));
		return prefixes;
	}

	bool IsStockPath(const std::wstring& path)
	{
		std::wstring normalized = path;
		if (normalized.rfind(L"\\\\?\\", 0) == 0)
		{
			normalized = normalized.substr(4);
		}
		const std::wstring lower = ToLower(normalized);
		for (const auto& prefix : g_state.prefixes)
		{
			if (lower.size() >= prefix.size() && lower.compare(0, prefix.size(), prefix) == 0)
			{
				return true;
			}
		}

		return false;
	}

	void WriteStateFile()
	{
		if (g_state.statePath.empty())
		{
			return;
		}

		char body[384] = {};
		const int length = sprintf_s(body,
			"[StashBlock]\r\nActive=%d\r\nRecord=%d\r\nKills=%llu\r\nLastKill=%ls\r\nLastKillTick=%llu\r\nUpdated=%llu\r\n",
			g_state.active ? 1 : 0,
			g_state.recordPresent ? 1 : 0,
			g_state.kills,
			g_state.lastKillName.empty() ? L"-" : g_state.lastKillName.c_str(),
			static_cast<unsigned long long>(g_state.lastKillTick),
			static_cast<unsigned long long>(GetTickCount64()));
		const std::wstring temp = g_state.statePath + L".tmp";
		HANDLE file = CreateFileW(temp.c_str(), GENERIC_WRITE, FILE_SHARE_READ, nullptr,
			CREATE_ALWAYS, FILE_ATTRIBUTE_TEMPORARY, nullptr);
		if (IS_HANDLE_VALID(file))
		{
			DWORD written = 0;
			WriteFile(file, body, static_cast<DWORD>(length), &written, nullptr);
			CloseHandle(file);
			MoveFileExW(temp.c_str(), g_state.statePath.c_str(), MOVEFILE_REPLACE_EXISTING);
		}
	}

	bool TryReadImagePath(DWORD pid, std::wstring& path)
	{
		HANDLE process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
		if (process == nullptr)
		{
			return false;
		}

		wchar_t buffer[1024] = {};
		DWORD size = static_cast<DWORD>(std::size(buffer));
		const BOOL ok = QueryFullProcessImageNameW(process, 0, buffer, &size);
		CloseHandle(process);
		if (!ok)
		{
			return false;
		}

		path.assign(buffer, size);
		return true;
	}

	bool KillProcess(DWORD pid)
	{
		HANDLE process = OpenProcess(PROCESS_TERMINATE, FALSE, pid);
		if (process == nullptr)
		{
			return false;
		}

		const BOOL ok = TerminateProcess(process, 1);
		CloseHandle(process);
		return ok != FALSE;
	}

	void ScanAndKill()
	{
		HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
		if (!IS_HANDLE_VALID(snapshot))
		{
			return;
		}

		const DWORD self = GetCurrentProcessId();
		PROCESSENTRY32W entry{};
		entry.dwSize = sizeof(entry);
		if (Process32FirstW(snapshot, &entry))
		{
			do
			{
				if (entry.th32ProcessID == 0 || entry.th32ProcessID == 4 || entry.th32ProcessID == self)
				{
					continue;
				}

				if (IsExcludedExe(entry.szExeFile))
				{
					continue;
				}

				std::wstring path;
				if (!TryReadImagePath(entry.th32ProcessID, path))
				{
					continue;
				}

				if (!IsStockPath(path))
				{
					continue;
				}

				const std::wstring name = BaseName(path);
				if (IsExcludedExe(name))
				{
					continue;
				}

				if (KillProcess(entry.th32ProcessID))
				{
					g_state.kills++;
					g_state.lastKillName = ClampForLog(name, 80);
					g_state.lastKillTick = GetTickCount64();
					Hardware::LogLine((L"stashblock: watchdog killed pid=" + std::to_wstring(entry.th32ProcessID)
						+ L" name=" + g_state.lastKillName
						+ L" path=" + ClampForLog(path, kMaxLoggedPath)).c_str());
					WriteStateFile();
				}
				else
				{
					const DWORD error = GetLastError();
					Hardware::LogLine((L"stashblock: watchdog kill failed pid=" + std::to_wstring(entry.th32ProcessID)
						+ L" name=" + ClampForLog(name, 80)
						+ L" err=" + std::to_wstring(error)).c_str());
				}
			} while (Process32NextW(snapshot, &entry));
		}

		CloseHandle(snapshot);
	}
}

int StockBlock::RunBlockedLaunch(int argc, const wchar_t* argv[])
{
	// Invoked as the IFEO Debugger: `KBInsydeColours.exe --stock-blocked <target> ...`.
	// The target process was created suspended by the loader and is terminated
	// by Windows as soon as this process exits without attaching as a debugger.
	std::wstring target;
	for (int i = 1; i < argc; ++i)
	{
		if (_wcsicmp(argv[i], L"--stock-blocked") == 0)
		{
			if (i + 1 < argc)
			{
				target = argv[i + 1];
			}
			break;
		}
	}

	if (target.empty())
	{
		for (int i = 1; i < argc; ++i)
		{
			if (_wcsicmp(argv[i], L"--stock-blocked") != 0)
			{
				target = argv[i];
				break;
			}
		}
	}

	const std::wstring name = BaseName(target);
	Hardware::LogLine((L"stashblock: blocked launch name=" + ClampForLog(name.empty() ? L"(unknown)" : name, 80)
		+ L" target=" + ClampForLog(target, kMaxLoggedPath)
		+ L" (IFEO Debugger; exit immediately)").c_str());
	return 0;
}

void StockBlock::Start()
{
	if (g_state.started)
	{
		return;
	}

	g_state.started = true;
	const std::wstring dir = StateDirectory();
	CreateDirectoryW(dir.c_str(), nullptr);
	g_state.recordPath = dir + L"\\oem-stash.json";
	g_state.statePath = dir + L"\\oem-block.ini";
	g_state.prefixes = BuildStockPrefixes();
	g_state.active = false;
	g_state.recordPresent = false;
	g_state.kills = 0;
	g_state.lastKillName.clear();
	g_state.lastKillTick = 0;
	g_state.nextPoll = 0;
	g_state.lastHeartbeat = 0;
	WriteStateFile();
}

void StockBlock::Tick()
{
	if (!g_state.started)
	{
		return;
	}

	const ULONGLONG now = GetTickCount64();
	if (now < g_state.nextPoll)
	{
		return;
	}

	g_state.nextPoll = now + kPollMs;

	const bool present = GetFileAttributesW(g_state.recordPath.c_str()) != INVALID_FILE_ATTRIBUTES;
	if (!present)
	{
		if (g_state.active)
		{
			g_state.active = false;
			g_state.recordPresent = false;
			WriteStateFile();
			Hardware::LogLine(L"stashblock: watchdog disarmed (oem-stash.json removed)");
		}
		else if (g_state.recordPresent)
		{
			g_state.recordPresent = false;
			WriteStateFile();
		}

		return;
	}

	if (!g_state.active)
	{
		g_state.active = true;
		g_state.recordPresent = true;
		g_state.lastHeartbeat = now;
		WriteStateFile();
		Hardware::LogLine(L"stashblock: watchdog armed (oem-stash.json present)");
	}
	else if (now - g_state.lastHeartbeat >= kHeartbeatMs)
	{
		g_state.lastHeartbeat = now;
		WriteStateFile();
	}

	ScanAndKill();
}

void StockBlock::Stop()
{
	if (!g_state.started)
	{
		return;
	}

	g_state.started = false;
	if (g_state.active || g_state.recordPresent)
	{
		g_state.active = false;
		g_state.recordPresent = false;
		WriteStateFile();
	}

	Hardware::LogLine(L"stashblock: watchdog stopped (helper exit)");
}
