#include "interop/monitor_api.h"
#include "interop/process_changes_api.h"
#include "interop/services_api.h"
#include "interop/startup_api.h"

_Static_assert(sizeof(NksFrameView) == 328, "C frame layout changed");
_Static_assert(sizeof(NksProcess) == 152, "C process layout changed");
_Static_assert(sizeof(NksBootData) == 24, "C boot identity layout changed");
_Static_assert(sizeof(NksProcessLossData) == 8, "C process loss layout changed");
_Static_assert(sizeof(NksGpuEngine) == 48 && sizeof(NksGpu) == 56 && sizeof(NksGpuData) == 16, "C GPU layout changed");
_Static_assert(sizeof(NksNetworkTransfer) == 56 && sizeof(NksNetworkTransferData) == 16, "C network transfer layout changed");
_Static_assert(sizeof(NksSessionSum) == 16 && sizeof(NksSession) == 152 && sizeof(NksSessionData) == 32, "C session layout changed");
_Static_assert(offsetof(NksProcess, name) == 136, "C UTF-16 name offset changed");
_Static_assert(sizeof(NksProcessExtra) == 88 && sizeof(NksProcessExtraData) == 24, "C process counter layout changed");
_Static_assert(sizeof(NksProcessExtension) == 112 && offsetof(NksProcessExtraData, extensions) == NKS_PROCESS_EXTRA_DATA_SIZE_V1,
    "C process extension layout changed");
_Static_assert(sizeof(NksServiceConfig) == 80 && sizeof(NksService) == 128, "C service layout changed");
_Static_assert(sizeof(NksServiceDetail) == 168 && sizeof(NksServiceFrameView) == 248, "C service detail layout changed");
_Static_assert(sizeof(NksStartupItem) == 80 && sizeof(NksStartupView) == 16, "C startup layout changed");

NksResult nks_test_c_version(NksMonitor** result)
{
    return nks_monitor_create(NKS_MONITOR_ABI_VERSION + 1, 250, 1, result);
}

NksResult nks_test_c_services_version(NksServices** result)
{
    return nks_services_create(NKS_SERVICES_ABI_VERSION + 1, result);
}
