@import Foundation;
@import IOKit;
@import ApplicationServices;
@import CoreGraphics;

#include "ioregistry.h"
#include "utils.h"

static CFTypeRef getCFStringRef(io_service_t service, char* key) {
    CFStringRef cfstring = CFStringCreateWithCString(kCFAllocatorDefault, key, kCFStringEncodingASCII);
    if (cfstring == NULL) return NULL;
    CFTypeRef result = IORegistryEntrySearchCFProperty(service, kIOServicePlane, cfstring, kCFAllocatorDefault, kIORegistryIterateRecursively);
    CFRelease(cfstring);
    return result;
}

static Boolean isMCDP29XXProxy(io_service_t proxy) {
    io_registry_entry_t parent = MACH_PORT_NULL;
    if (IORegistryEntryGetParentEntry(proxy, kIOServicePlane, &parent) != KERN_SUCCESS) {
        return false;
    }

    Boolean isMCDP29XX = false;
    CFTypeRef providerClass = IORegistryEntryCreateCFProperty(
        parent,
        CFSTR("EPICProviderClass"),
        kCFAllocatorDefault,
        0
    );
    if (providerClass != NULL && CFGetTypeID(providerClass) == CFStringGetTypeID()) {
        isMCDP29XX = CFStringCompare(providerClass, CFSTR("AppleDCPMCDP29XX"), 0) == kCFCompareEqualTo;
    }

    if (providerClass != NULL) {
        CFRelease(providerClass);
    }
    IOObjectRelease(parent);
    return isMCDP29XX;
}

CGDisplayCount getOnlineDisplayInfos(DisplayInfos* displayInfos) {
    // Getting online display list and count
    CGDisplayCount screenCount = 0;
    CGDirectDisplayID screenList[MAX_DISPLAYS];
    if (CGGetOnlineDisplayList(MAX_DISPLAYS, screenList, &screenCount) != kCGErrorSuccess) {
        return 0;
    }

    int validDisplayCount = 0;
    // Fetching each display infos from IOKit
    for (int i = 0; i < (int)screenCount && validDisplayCount < MAX_DISPLAYS; i++) {
        DisplayInfos *currDisplay = displayInfos + validDisplayCount;
        memset(currDisplay, 0, sizeof(DisplayInfos));
        currDisplay->id = screenList[i];

        // This is a private API, but it's a shortcut to get the system UUID
        CFDictionaryRef displayInfoDict = CoreDisplay_DisplayCreateInfoDictionary(currDisplay->id);
        if (displayInfoDict == NULL) {
            // Skip virtual displays that don't provide info dictionary
            continue;
        }

        currDisplay->serial = CGDisplaySerialNumber(currDisplay->id);
        currDisplay->model = CGDisplayModelNumber(currDisplay->id);
        currDisplay->vendor = CGDisplayVendorNumber(currDisplay->id);

        CFStringRef uuidRef = CFDictionaryGetValue(displayInfoDict, CFSTR("kCGDisplayUUID"));
        CFStringRef ioLocRef = CFDictionaryGetValue(displayInfoDict, CFSTR("IODisplayLocation"));

        // Skip virtual displays (like Sidecar/AirPlay) that don't have required properties
        if (uuidRef == NULL || ioLocRef == NULL) {
            CFRelease(displayInfoDict);
            continue;
        }

        currDisplay->uuid = [[(NSString *)uuidRef copy] autorelease];
        currDisplay->ioLocation = [[(NSString *)ioLocRef copy] autorelease];
        CFRelease(displayInfoDict);

        // Retrieving IORegistry entry for display
        currDisplay->adapter = IORegistryEntryCopyFromPath(kIOMainPortDefault, (CFStringRef)currDisplay->ioLocation);
        if (currDisplay->adapter == MACH_PORT_NULL) {
            continue;
        }

        // If successful, we can retrieve the EDID UUID, and other display attributes
        CFTypeRef edidRef = getCFStringRef(currDisplay->adapter, "EDID UUID");
        if (edidRef != NULL) {
            if (CFGetTypeID(edidRef) == CFStringGetTypeID()) {
                currDisplay->edid = [[(NSString *)edidRef copy] autorelease];
            }
            CFRelease(edidRef);
        }
        CFTypeRef displayAttrs = getCFStringRef(currDisplay->adapter, "DisplayAttributes");
        if (displayAttrs != NULL) {
            if (CFGetTypeID(displayAttrs) == CFDictionaryGetTypeID()) {
                NSDictionary* displayAttrsNS = (NSDictionary*)displayAttrs;
                NSDictionary* productAttrs = [displayAttrsNS objectForKey:@"ProductAttributes"];
                if (productAttrs) {
                    NSString *prodName = [productAttrs objectForKey:@"ProductName"] ?: @"Unknown Display";
                    NSString *mfg = [productAttrs objectForKey:@"ManufacturerID"];
                    NSString *alphaSer = [productAttrs objectForKey:@"AlphanumericSerialNumber"];
                    currDisplay->productName = [[prodName copy] autorelease];
                    if (mfg) currDisplay->manufacturer = [[mfg copy] autorelease];
                    if (alphaSer) currDisplay->alphNumSerial = [[alphaSer copy] autorelease];
                }
            }
            CFRelease(displayAttrs);
        }

        validDisplayCount++;
    }

    return validDisplayCount;
}

void releaseDisplayInfos(DisplayInfos* displayInfos, CGDisplayCount count) {
    if (displayInfos == NULL) return;
    for (CGDisplayCount i = 0; i < count; i++) {
        if (displayInfos[i].adapter != MACH_PORT_NULL) {
            IOObjectRelease(displayInfos[i].adapter);
            displayInfos[i].adapter = MACH_PORT_NULL;
        }
    }
}

static kern_return_t getIORegistryRootIterator(io_iterator_t* iter) {
    *iter = MACH_PORT_NULL;
    io_registry_entry_t root = IORegistryGetRootEntry(kIOMainPortDefault);
    if (root == MACH_PORT_NULL) return KERN_FAILURE;
    kern_return_t ret = IORegistryEntryCreateIterator(root, kIOServicePlane, kIORegistryIterateRecursively, iter);
    IOObjectRelease(root);
    if (ret != KERN_SUCCESS && *iter != MACH_PORT_NULL) {
        IOObjectRelease(*iter);
        *iter = MACH_PORT_NULL;
    }
    return ret;
}

DDCTransport getDisplayDDCTransport(DisplayInfos* displayInfos) {

    DDCTransport transport = {
        .service = NULL,
        .chipAddress = DDC_CHIP_ADDRESS_DEFAULT,
    };
    if (displayInfos == NULL || displayInfos->adapter == MACH_PORT_NULL) {
        return transport;
    }

    uint64_t selectedAdapterID;
    if (IORegistryEntryGetRegistryEntryID(displayInfos->adapter, &selectedAdapterID) != KERN_SUCCESS) {
        return transport;
    }

    // Creating IORegistry iterator
    io_iterator_t iter;
    if (getIORegistryRootIterator(&iter) != KERN_SUCCESS) {
        return transport;
    }

    Boolean framebufferMatchesDisplay = false;
    io_service_t service;

	// Iterating through IORegistry
    while ((service = IOIteratorNext(iter)) != MACH_PORT_NULL) {
        if (IOObjectConformsTo(service, "IOMobileFramebuffer")) {
            uint64_t framebufferID;
            framebufferMatchesDisplay =
                IORegistryEntryGetRegistryEntryID(service, &framebufferID) == KERN_SUCCESS &&
                framebufferID == selectedAdapterID;
            IOObjectRelease(service);
            continue;
        }

        // Searching for DCPAVServiceProxy associated with the selected display
        io_name_t name;
        IORegistryEntryGetName(service, name);
        if (!framebufferMatchesDisplay || !STR_EQ(name, "DCPAVServiceProxy")) {
            IOObjectRelease(service);
            continue;
        }

        // Creating IOAVServiceRef from DCPAVServiceProxy
        IOAVServiceRef avService = IOAVServiceCreateWithService(kCFAllocatorDefault, service);
        if (avService == NULL) {
            IOObjectRelease(service);
            continue;
        }

        CFStringRef location = getCFStringRef(service, "Location");
        Boolean isExternal = location != NULL &&
            CFGetTypeID(location) == CFStringGetTypeID() &&
            CFStringCompare(CFSTR("External"), location, 0) == kCFCompareEqualTo;
        if (location != NULL) {
            CFRelease(location);
        }

        if (!isExternal) {
            CFRelease(avService);
            IOObjectRelease(service);
            continue;
        }

        transport.service = avService;
        // MCDP29xx routes DDC through chip address 0xB7.
        transport.chipAddress = isMCDP29XXProxy(service)
            ? DDC_CHIP_ADDRESS_MCDP29XX
            : DDC_CHIP_ADDRESS_DEFAULT;
        IOObjectRelease(service);
        IOObjectRelease(iter);
        return transport;
    }

    IOObjectRelease(iter);
    return transport;
}
