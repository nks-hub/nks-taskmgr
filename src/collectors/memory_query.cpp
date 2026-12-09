#include <phnt_windows.h>
#include <phnt.h>
#include "memory_query.hpp"

#include <array>
#include <limits>

namespace nks {
namespace {

template<class T>
bool read(NKS_SYSTEM_QUERY query, SYSTEM_INFORMATION_CLASS informationClass, T& value, ULONG minimumBytes)
{
    ULONG returned = 0;
    return NT_SUCCESS(query(informationClass, &value, sizeof(value), &returned))
        && returned >= minimumBytes && returned <= sizeof(value);
}

}

SystemMemory querySystemMemory(NKS_SYSTEM_QUERY query)
{
    if (!query) return {};
    SYSTEM_BASIC_INFORMATION basic{};
    SYSTEM_PERFORMANCE_INFORMATION performance{};
    SYSTEM_FILECACHE_INFORMATION cache{};
    if (!read(query, SystemBasicInformation, basic, sizeof(basic))
        || !read(query, SystemPerformanceInformation, performance,
            offsetof(SYSTEM_PERFORMANCE_INFORMATION, NonPagedPoolPages) + sizeof(performance.NonPagedPoolPages))
        || !read(query, SystemFileCacheInformation, cache,
            offsetof(SYSTEM_FILECACHE_INFORMATION, CurrentSizeIncludingTransitionInPages) + sizeof(cache.CurrentSizeIncludingTransitionInPages))
        || !basic.PageSize)
        return {};

    const std::array<std::uint64_t, 7> pages{basic.NumberOfPhysicalPages, performance.AvailablePages,
        performance.CommittedPages, performance.CommitLimit, cache.CurrentSizeIncludingTransitionInPages,
        performance.PagedPoolPages, performance.NonPagedPoolPages};
    std::array<std::uint64_t, 7> bytes{};
    for (std::size_t i = 0; i < pages.size(); ++i) {
        if (pages[i] > std::numeric_limits<std::uint64_t>::max() / basic.PageSize) return {};
        bytes[i] = pages[i] * basic.PageSize;
    }
    SystemMemory memory{bytes[0], bytes[1], bytes[2], bytes[3], bytes[4], bytes[5], bytes[6], SampleState::valid};
    // The list query needs no privilege (only purging does), so a standard user reads it too.
    SYSTEM_MEMORY_LIST_INFORMATION lists{};
    if (!read(query, SystemMemoryListInformation, lists, offsetof(SYSTEM_MEMORY_LIST_INFORMATION, RepurposedPagesByPriority)))
        return memory;
    // The lists are subsets of physical memory; bounding each count first keeps the sums and byte products from overflowing.
    const auto physical = basic.NumberOfPhysicalPages;
    std::uint64_t standby = 0;
    for (const auto count : lists.PageCountByPriority) {
        if (count > physical) return memory;
        standby += count;
    }
    for (const auto count : {lists.ModifiedPageCount, lists.ModifiedNoWritePageCount, lists.FreePageCount, lists.ZeroPageCount})
        if (count > physical) return memory;
    const std::uint64_t modified = std::uint64_t{lists.ModifiedPageCount} + lists.ModifiedNoWritePageCount;
    const std::uint64_t free = std::uint64_t{lists.FreePageCount} + lists.ZeroPageCount;
    if (modified + standby + free > physical) return memory;
    memory.modifiedBytes = modified * basic.PageSize;
    memory.standbyBytes = standby * basic.PageSize;
    memory.freeBytes = free * basic.PageSize;
    memory.listState = SampleState::valid;
    return memory;
}

}
