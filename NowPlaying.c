// Prints the now-playing elapsed time (seconds) or "none".
// macOS 15.4+ only answers MRMediaRemoteGetNowPlayingInfo for Apple-signed
// processes, so Edgepad loads this into /usr/bin/perl via DynaLoader.
#include <dlfcn.h>
#include <stdio.h>
#include <dispatch/dispatch.h>
#include <CoreFoundation/CoreFoundation.h>

typedef void (*GetInfo)(dispatch_queue_t, void (^)(CFDictionaryRef));

static double num(CFDictionaryRef d, CFStringRef k, double fallback) {
    CFNumberRef n = d ? CFDictionaryGetValue(d, k) : NULL;
    double v = fallback;
    if (n && CFGetTypeID(n) == CFNumberGetTypeID()) CFNumberGetValue(n, kCFNumberDoubleType, &v);
    return v;
}

void edgepad_elapsed(void) {
    void *h = dlopen("/System/Library/PrivateFrameworks/MediaRemote.framework/MediaRemote", RTLD_LAZY);
    GetInfo get = h ? (GetInfo)dlsym(h, "MRMediaRemoteGetNowPlayingInfo") : NULL;
    if (!get) { puts("none"); return; }
    dispatch_semaphore_t done = dispatch_semaphore_create(0);
    get(dispatch_get_global_queue(0, 0), ^(CFDictionaryRef d) {
        double e = num(d, CFSTR("kMRMediaRemoteNowPlayingInfoElapsedTime"), -1);
        double rate = num(d, CFSTR("kMRMediaRemoteNowPlayingInfoPlaybackRate"), 0);
        CFDateRef t = d ? CFDictionaryGetValue(d, CFSTR("kMRMediaRemoteNowPlayingInfoTimestamp")) : NULL;
        double ts = (t && CFGetTypeID(t) == CFDateGetTypeID()) ? CFDateGetAbsoluteTime(t) : CFAbsoluteTimeGetCurrent();
        if (e >= 0) printf("%f\n", e + (CFAbsoluteTimeGetCurrent() - ts) * rate); else puts("none");
        fflush(stdout);
        dispatch_semaphore_signal(done);
    });
    dispatch_semaphore_wait(done, dispatch_time(DISPATCH_TIME_NOW, 2 * NSEC_PER_SEC));
}
