package az.qrlog.app;

import android.Manifest;
import android.content.Context;
import android.content.pm.PackageManager;
import android.location.Location;
import android.location.LocationManager;
import android.os.Build;

import com.getcapacitor.JSObject;
import com.getcapacitor.Plugin;
import com.getcapacitor.PluginCall;
import com.getcapacitor.PluginMethod;
import com.getcapacitor.annotation.CapacitorPlugin;

import org.json.JSONObject;

/**
 * «Is a mock-location app feeding this phone its position?» — for the scan screen (frontend/src/lib/mockLocation.ts).
 *
 * Audit 03.12.2026, P1-6: the poster's photo is enough to scan from home, and the one thing left in the way is the
 * position the phone reports, which a «Fake GPS» app sets to anything. A web page cannot tell; Android marks every
 * position such an app supplies (Location.isMock, isFromMockProvider before Android 12). This reads that mark off the
 * newest position the phone already knows — the one the WebView's own geolocation has just been handed — and answers
 * true, false, or null when it cannot say. The owner's answer (04.12.2026): «Saxta GPS-i tut»; the server records it
 * and the admin sees it, the scan is never refused over it.
 *
 * It never ASKS for a permission. In this app a location question and a camera question at the same time crash it
 * (both go through BridgeWebChromeClient's one permission listener), so it only reads what the location permission
 * already allows and answers null without it. A signal, not proof: a rooted phone can hide the mark.
 */
@CapacitorPlugin(name = "MockLocation")
public class MockLocationPlugin extends Plugin {

    @PluginMethod
    public void check(PluginCall call) {
        JSObject answer = new JSObject();
        try {
            Location newest = newestKnownLocation();
            if (newest == null) {
                answer.put("mock", JSONObject.NULL);
            } else {
                boolean mock = Build.VERSION.SDK_INT >= Build.VERSION_CODES.S ? newest.isMock() : newest.isFromMockProvider();
                answer.put("mock", mock);
                answer.put("ageMs", System.currentTimeMillis() - newest.getTime());
            }
        } catch (Exception e) {
            // Whatever the phone did, the scan is not the place to find out: unknown.
            answer.put("mock", JSONObject.NULL);
        }
        call.resolve(answer);
    }

    /** The most recent position any enabled provider holds — null without the permission or without a position. */
    private Location newestKnownLocation() {
        Context context = getContext();
        boolean fine = context.checkSelfPermission(Manifest.permission.ACCESS_FINE_LOCATION) == PackageManager.PERMISSION_GRANTED;
        boolean coarse = context.checkSelfPermission(Manifest.permission.ACCESS_COARSE_LOCATION) == PackageManager.PERMISSION_GRANTED;
        if (!fine && !coarse) {
            return null;
        }
        LocationManager manager = (LocationManager) context.getSystemService(Context.LOCATION_SERVICE);
        if (manager == null) {
            return null;
        }
        Location newest = null;
        for (String provider : manager.getProviders(true)) {
            Location known;
            try {
                known = manager.getLastKnownLocation(provider);
            } catch (SecurityException e) {
                continue;
            }
            if (known != null && (newest == null || known.getTime() > newest.getTime())) {
                newest = known;
            }
        }
        return newest;
    }
}
