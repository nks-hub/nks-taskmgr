#pragma once

#include "history_store_format.hpp"
#include <mutex>

/// File access of the history store: one verified directory and regular files opened relative to it.
namespace nks::history::files {

inline constexpr std::size_t blockBytes = 256 * 1024;
inline constexpr std::size_t maximumListedEntries = 65536, maximumDayFiles = 4096;
inline constexpr std::wstring_view lockName = L"writer.lock";

class Handle {
public:
    Handle() = default;
    explicit Handle(void* value) noexcept : value(value) {}
    Handle(Handle&& other) noexcept : value(other.release()) {}
    Handle& operator=(Handle&& other) noexcept { if (this != &other) reset(other.release()); return *this; }
    ~Handle() { reset(); }
    void* get() const noexcept { return value; }
    explicit operator bool() const noexcept { return value != nullptr; }
    void* release() noexcept { const auto result = value; value = nullptr; return result; }
    void reset(void* next = nullptr) noexcept;

private:
    void* value{};
};

struct FileIdentity {
    std::uint64_t volume{};
    std::array<std::uint8_t, 16> id{};
    bool operator==(const FileIdentity&) const = default;
};

struct DayEntry {
    std::uint32_t day{};
    bool temporary{};
    std::uint64_t size{};
};

/// read shares everything; readStable denies writers and deleters; write is the day file of the writer; writeTemporary can
/// also be renamed; remove only deletes; lock and probe ask for write access to the lock file, lock denying it to others.
enum class Access { read, readStable, write, writeTemporary, remove, lock, probe };
/// existing opens, always opens or creates, fresh creates and fails when the name is taken. Nothing ever truncates.
enum class Create { existing, always, fresh };

std::wstring dayName(std::uint32_t day, bool temporary = false);

class Directory {
public:
    /// Opens, and with create makes, the directory. strict refuses a link in any component of the path.
    Directory(const std::wstring& path, bool create, bool strict);
    /// Opens a leaf of this directory and verifies that it is a regular file with one link. An empty handle means the file
    /// does not exist; everything else that prevents the open throws StoreError. created reports a new file.
    Handle open(std::wstring_view leaf, Access access, Create create, bool* created = nullptr) const;
    /// Day and temporary files of the store, oldest first; other names are skipped.
    std::vector<DayEntry> list() const;
    /// Gives the open file the leaf name in the directory it lives in, replacing a file of that name.
    static void rename(void* file, std::wstring_view leaf);
    static void remove(void* file);

private:
    Handle handle;
    mutable std::mutex listMutex;
    mutable std::vector<std::byte> listBuffer;
};

/// A read that Windows refused or failed. It is kept apart from the end of the file: what a day holds is decided only
/// by a real end of the file or by a record that fails its checks, never by a read that did not happen.
class ReadError : public StoreError {
public:
    explicit ReadError(std::uint32_t windows) : StoreError(ErrorKind::io, windows, "History store read failed") {}
};

bool elevated() noexcept;
std::uint64_t size(void* file);
FileIdentity identity(void* file);
/// Reads up to out.size() bytes at the offset; a short count means the end of the file. A read that fails throws ReadError.
std::size_t readAt(void* file, std::uint64_t offset, std::span<std::byte> out);
void writeAt(void* file, std::uint64_t offset, std::span<const std::byte> data);
void truncate(void* file, std::uint64_t size);
void flush(void* file);

/// Reads records one block at a time and stops at the first one that is incomplete, too long or fails its checksum.
/// A block that cannot be read throws ReadError; the reader stays behind the last record it returned.
class RecordReader {
public:
    RecordReader(void* file, std::uint64_t start, std::uint64_t limit);
    bool next(format::RecordType& type, std::span<const std::byte>& payload);
    /// Offset behind the last record returned.
    std::uint64_t offset() const noexcept { return position; }

private:
    bool ensure(std::size_t bytes);
    void* file;
    std::uint64_t position, limit, blockStart{};
    std::size_t blockSize{};
    std::vector<std::byte> block;
};

/// Result of walking the records of a file from an offset.
struct Scan {
    std::uint64_t validEnd{};
    std::uint64_t frames{};
    /// Windows error of the read that stopped the walk, zero when it ended at the end of the data, at a record that fails
    /// a check or by the visitor. With an error, what lies behind validEnd is not known to be invalid: it was not read.
    std::uint32_t readError{};
};

/// Applies definitions to the tables and hands every valid frame to visit(offset, view); stops at the first record that
/// fails a check, at a read that fails or when visit returns false. validEnd is the offset behind the last accepted
/// record, and the tables hold what was defined up to it.
template<class Visit>
Scan scan(void* file, format::Tables& tables, std::uint64_t start, std::uint64_t limit, Visit&& visit)
{
    Scan result{start, 0};
    RecordReader reader(file, start, limit);
    format::RecordType type{};
    std::span<const std::byte> payload;
    try {
        while (reader.next(type, payload)) {
            if (type == format::RecordType::frame) {
                format::FrameView view;
                if (!format::parseFrame(payload, view) || !tables.validate(view)) break;
                if (!visit(result.validEnd, view)) break;
                ++result.frames;
            } else if (!tables.define(type, payload)) break;
            result.validEnd = reader.offset();
        }
    } catch (const ReadError& error) { result.readError = error.windows; }
    return result;
}

}
