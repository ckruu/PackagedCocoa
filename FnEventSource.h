#pragma once

#include "stdafx.h"
#include <atomic>
#include <deque>
#include <mutex>
#include <thread>

// Standalone Fn-key event source (spec-events.md §3.2 / §5.2).
//
// Owns the AcpiBridge notify device (ACPI\CLV0001\1, IOCTL 0x322404/0x322408)
// ONLY while the stock stack is absent: CCDCHUService not Running/Start-Pending,
// no FnKey process, and AppSettings(1,12) != 1 for two consecutive 2 s checks.
// Every notify value is published to the named pipe \\.\pipe\ClevoKbFnEvents
// and the rotating fn-events.log fallback, and the engine state is mirrored to
// fn-engine.ini for the app. The driver keeps ONE event slot per device
// context, so this class is the only 0x322404 caller in the process and
// releases (CloseHandle) immediately when the stock stack reappears.
class FnEventSource
{
public:
	enum class State
	{
		Unknown,
		Passive,
		Owned,
		Unavailable,
	};

	static FnEventSource& Instance();

	void Start();
	void Tick();
	void Stop();

	// DEBUG ONLY (fnsim test command): publishes a value exactly like the
	// device loop would, without touching the AcpiBridge device or OutLog.
	void InjectForTest(unsigned long value);

	State CurrentState() const { return m_state; }
	static const wchar_t* StateName(State state);

private:
	FnEventSource() = default;
	FnEventSource(const FnEventSource&) = delete;
	FnEventSource& operator=(const FnEventSource&) = delete;

	void EvaluateOwnership();
	void PollSimFile();
	bool Acquire();
	void Release();
	void SetState(State next, const std::wstring& reason);
	void Publish(unsigned long value, bool fromDevice);
	void AppendLog(const std::string& line);
	void WriteStateFile();
	void PushQueue(const std::string& line);
	bool PopQueue(std::string& line);
	void ClearQueue();
	void PipeThreadMain();

	State m_state = State::Unknown;
	bool m_started = false;
	ULONGLONG m_nextCheck = 0;
	int m_quietChecks = 0;
	unsigned long m_lastValue = 0;
	ULONGLONG m_lastValueTick = 0;

	HANDLE m_device = INVALID_HANDLE_VALUE;
	HANDLE m_event = nullptr;

	std::wstring m_logPath;
	std::wstring m_statePath;
	std::wstring m_simPath;
	FILETIME m_simStamp{};
	LONG m_simStampHigh = 0;
	long long m_simSize = -1;
	bool m_simStampValid = false;

	std::thread m_pipeThread;
	HANDLE m_stopEvent = nullptr;
	std::atomic<bool> m_pipeStop{ false };
	std::atomic<bool> m_clientConnected{ false };
	std::mutex m_queueMutex;
	std::deque<std::string> m_queue;
};
