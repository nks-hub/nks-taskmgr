#pragma once
#include "core/hardware.hpp"
#include "device_guard.hpp"
#include <cstdint>
#include <optional>
#include <utility>

namespace nks {
/// What a disk reports about itself. A disk that is not powered up is not asked: it then carries its power state only.
struct DiskHardware {
    std::vector<HardwareFact> facts;
    DevicePower power{DevicePower::unknown};
    /// STORAGE_BUS_TYPE; zero when the disk did not report it.
    std::uint32_t busType{};
    DiskMedia media{DiskMedia::unknown};
    std::optional<std::uint32_t> number;
};
/// nodeState is the power state the PnP manager last recorded for the disk, when it is known. A disk that is not
/// powered up is asked for nothing but its device number, which the driver assigned when the disk started and which
/// a handle without access rights may read; with knownNumber the caller has it already and such a disk is left alone.
DiskHardware diskHardware(const std::wstring& path, std::optional<std::uint32_t> nodeState, std::optional<std::uint32_t> knownNumber = std::nullopt);
/// Power state from the device node and from a handle that carries no access to the disk; neither wakes it.
DevicePower diskPower(const std::wstring& path, std::optional<std::uint32_t> nodeState);
/// Health and temperature. This sends commands to the disk, so decideDiskHealth has to allow it first.
/// afterActivity marks a disk that is only read once it has been used.
std::vector<HardwareFact> diskHealth(const std::wstring& path, bool afterActivity);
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
