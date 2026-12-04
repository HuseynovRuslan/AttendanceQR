package az.qrlog.app;

import android.os.Bundle;

import com.getcapacitor.BridgeActivity;

public class MainActivity extends BridgeActivity {
    @Override
    public void onCreate(Bundle savedInstanceState) {
        // The app's own plugins are registered before the bridge starts. MockLocation: is a mock-location app supplying
        // the position (audit 03.12.2026, P1-6) — see MockLocationPlugin.
        registerPlugin(MockLocationPlugin.class);
        super.onCreate(savedInstanceState);
    }
}
