package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.model.Member
import com.natvlabs.messagelink.model.OutgoingFile

/** An answer from the route left behind, or for a file already sent or unpicked, cannot remove a chip or put up a refusal now. */
internal fun currentFileRefusals(checked: Member, current: Member, attached: List<OutgoingFile>, refusals: List<Pair<OutgoingFile, String?>>): List<Pair<OutgoingFile, String?>> =
    if (checked.chatId != current.chatId || checked.service != current.service || checked.route != current.route) emptyList()
    else refusals.filter { (file, reason) -> reason != null && attached.any { it === file } }
