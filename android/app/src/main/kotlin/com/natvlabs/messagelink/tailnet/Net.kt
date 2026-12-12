package com.natvlabs.messagelink.tailnet

import android.content.Context
import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import java.net.NetworkInterface
import com.natvlabs.messagelink.gobind.tailnet.Tailnet

/**
 * Hands the phone's networks to the node. Android refuses Go the netlink socket, so it can neither list interfaces nor
 * read the default route (tsnet fails to start with "netlinkrib: permission denied"); Java can, and Tailscale's own
 * Android app passes them over the same way.
 */
object Net {
    private var watching = false

    /** Sends the interfaces and the default network's interface as they are now. Called before every start. */
    fun push(context: Context) {
        val lines = ArrayList<String>()
        for (ni in NetworkInterface.getNetworkInterfaces()?.toList().orEmpty()) {
            try {
                val flags = buildString {
                    if (ni.isUp) append('u')
                    if (ni.isLoopback) append('l')
                    if (ni.isPointToPoint) append('p')
                    if (ni.supportsMulticast()) append('m')
                }
                val addrs = ni.interfaceAddresses.mapNotNull { a ->
                    a.address?.hostAddress?.substringBefore('%')?.let { "$it/${a.networkPrefixLength}" }
                }.joinToString(",")
                lines.add("${ni.name}\t${ni.index}\t${ni.mtu}\t$flags\t$addrs")
            } catch (e: java.net.SocketException) {
                // An interface that went away while being read is simply left out.
            }
        }
        Tailnet.setInterfaces(lines.joinToString("\n"))
        val connectivity = context.getSystemService(ConnectivityManager::class.java)
        Tailnet.setDefaultRoute(connectivity.getLinkProperties(connectivity.activeNetwork)?.interfaceName.orEmpty())
    }

    /** Passes every change of the default network on to the node, for the life of the process. */
    @Synchronized
    fun watch(context: Context) {
        if (watching) return
        watching = true
        val app = context.applicationContext
        app.getSystemService(ConnectivityManager::class.java).registerDefaultNetworkCallback(object : ConnectivityManager.NetworkCallback() {
            override fun onAvailable(network: Network) {
                push(app)
                Tailnet.networkChanged()
            }

            override fun onLost(network: Network) {
                push(app)
                Tailnet.networkChanged()
            }

            // Only a real difference counts here (Poll): a network re-announcing itself overnight would otherwise
            // cost a radio-using check each time.
            override fun onLinkPropertiesChanged(network: Network, properties: LinkProperties) {
                push(app)
                Tailnet.linkChanged()
            }
        })
    }
}
