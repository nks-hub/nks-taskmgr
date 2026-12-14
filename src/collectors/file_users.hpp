#pragma once

#include "process_details.hpp"
#include <functional>
#include <span>
#include <string>
#include <string_view>

namespace nks {

/// One open handle that refers to a target of a file users scan.
struct FileUserFinding {
    ProcessIdentity identity;
    std::wstring name, path;
    std::uint64_t handle{};
    std::uint32_t grantedAccess{}, typeIndex{}, match{}, target{};
    details::HandleFingerprint fingerprint;
};

/// Receives the frames of one scan. False means that nobody reads them any more and ends the scan.
/// last is set for one frame only, the one that ends a scan without a failure, and that frame alone carries the
/// finished phase. The position of a frame never lies behind a finding that has not been handed over yet.
class FileUsersSink {
public:
    virtual bool frame(const details::FileUsersProgress& progress, std::span<const FileUserFinding> rows, bool last) = 0;
protected:
    ~FileUsersSink() = default;
};

/// Looks through the file handles of every process, or of scopePid alone, for the targets of the request.
///
/// The scan publishes the handle it is about to examine before it asks the system anything about it, and a second
/// thread sends that position every 100 ms with the time of this process's own clock and the findings made so far.
/// A query on a file object that is busy with synchronous I/O never returns, so the reader of the frames is the one
/// that notices a position that does not move, ends this process and starts another scan behind that position.
/// Nothing here measures time against a limit of its own:
/// - the computer sleeps: both threads stop together and continue where they were; the reader counts at most 250 ms
///   for the step between two frames, so the hours on the clock give no position up;
/// - the process is suspended: no frame is sent, so the reader sees silence and not a position that stands still;
/// - a frame cannot be written: the sink reports it (the worker's sink ends the process), because the reader has gone;
/// - the reader's own limit ends first: it ends the process, which needs no cooperation from the scan thread.
///
/// Returns ok after the last frame; any other state means that no last frame was sent.
details::ResultState scanFileUsers(const ProcessDetailsRequest& request, FileUsersSink& sink, ProcessDetailsResult& failure);

/// How a handle name relates to a target: fileUserMatchPath for the target itself (or one of its streams),
/// fileUserMatchUnder for something below a directory target, 0 otherwise. Both names are device paths.
std::uint32_t matchFileUserName(std::wstring_view name, std::wstring_view target, bool directory) noexcept;

/// The device part of a device path ("\Device\HarddiskVolume3"), empty when the path has none.
std::wstring_view fileUserVolume(std::wstring_view name) noexcept;

/// The form in which the name of a handle and a target are compared. A file on a network share is named after the
/// way it was opened: through a drive letter the name carries the redirector and the connection
/// ("\Device\Mup\;LanmanRedirector\;Z:0000000000012345\server\share\x"), the mapping of that drive names the
/// redirector's own device ("\Device\LanmanRedirector\;Z:0000000000012345\server\share"), and by its UNC path the
/// same file is "\Device\Mup\server\share\x". Every one of them becomes the last form; any other name is
/// returned as it is. The result is name itself or lies in storage, which the caller keeps between calls and
/// which must not hold name.
std::wstring_view comparableFileUserName(std::wstring_view name, std::wstring& storage);

/// The device path of a drive or UNC path in its comparable form, without opening anything. mapping gives the
/// current mapping of a drive letter as QueryDosDevice names it, empty for a letter without one. A drive made by
/// subst maps to another path, which is followed; a chain of such drives that does not end is refused.
bool fileUserDevicePath(std::wstring_view path, const std::function<std::wstring(wchar_t)>& mapping, std::wstring& native);

/// The same with the drive mappings of this session.
bool fileUserDevicePath(std::wstring_view path, std::wstring& native);

/// The handle a process keeps on its current directory, 0 when it cannot be read. The value comes from the process
/// parameters, which are not a documented interface: it is read only on a known system and inside the size the block
/// states, and a caller trusts it only for a handle it found in the handle table.
std::uint64_t readCurrentDirectoryHandle(HANDLE process) noexcept;

}
