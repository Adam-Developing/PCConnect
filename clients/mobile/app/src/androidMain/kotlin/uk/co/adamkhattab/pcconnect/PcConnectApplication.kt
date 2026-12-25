package uk.co.adamkhattab.pcconnect

import android.app.Application
import uk.co.adamkhattab.pcconnect.data.PcConnectApi
import uk.co.adamkhattab.pcconnect.data.ReminderOfflineStore
import uk.co.adamkhattab.pcconnect.data.TokenStore

class PcConnectApplication : Application() {

    lateinit var tokenStore: TokenStore
        private set

    lateinit var offlineStore: ReminderOfflineStore
        private set

    lateinit var api: PcConnectApi
        private set

    override fun onCreate() {
        super.onCreate()

        tokenStore = TokenStore(AndroidKeystoreKeyValueStorage(this))
        offlineStore = ReminderOfflineStore(AndroidKeystoreOfflineStorage(this))
        api = PcConnectApi(
            tokens = tokenStore,
            defaultBaseUrl = BuildConfig.DEFAULT_API_BASE_URL,
            clientVersion = BuildConfig.VERSION_NAME,
        )
    }
}
