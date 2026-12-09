#pragma once
#include "core/hardware.hpp"
#include <cstdint>
#include <utility>

namespace nks {
std::vector<HardwareFact> diskHardware(const std::wstring& path);
std::vector<HardwareFact> diskHealth(const std::wstring& path);
std::vector<HardwareFact> decodeNvmeHealth(std::span<const std::byte> descriptor);

/// Local volumes with the physical disks they occupy, and the volumes holding Windows and the page files.
struct VolumeLayout {
    struct Volume {
        std::wstring name;
        /// Disk number and extent length in bytes.
        std::vector<std::pair<std::uint32_t, std::uint64_t>> extents;
        /// File system size; zero for a volume without a readable file system.
        std::uint64_t formattedBytes{};
    };
    std::vector<Volume> volumes;
    std::wstring systemVolume;
    std::vector<std::wstring> pageFileVolumes;
    bool volumesValid{}, pageFilesValid{};
};
VolumeLayout volumeLayout();
/// "Formátovaná kapacita", "Systémový disk" and "Stránkovací soubor" of one disk number.
std::vector<HardwareFact> volumeFacts(const VolumeLayout& layout, std::uint32_t disk);
}
