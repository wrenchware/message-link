package com.natvlabs.messagelink.ui

import com.natvlabs.messagelink.model.Chat

/** A number Add to contacts offers, and the name the Contacts app's form starts with: one given in Message Link, or none. */
data class ContactOffer(val number: String, val name: String?)

/**
 * What Add to contacts offers for [chat]: a number no contact has, to save in the phone's own Contacts app. Someone the service shows by name is a contact
 * already, as Google Messages and Voice take names from contacts, so only a member shown by its bare number is offered; a merge offers
 * its members shown that way. A member named in Message Link (Member.customName) is offered too, as the PC does (AddContactDialog.OffersAsync): that name
 * hides whether the service knows the person, and it fills the form. A group offers none.
 */
fun contactOffers(chat: Chat): List<ContactOffer> =
    if (chat.group) emptyList() else (chat.members + chat.callOnly)
        .filter { member -> member.customName || !(member.title ?: chat.title).any(Char::isLetter) }
        .mapNotNull { member -> member.phone?.takeIf(String::isNotBlank)?.let { ContactOffer(it, member.title.takeIf { member.customName }) } }
        // One number however it is written, its country code kept (the PC's GoogleContacts.Canonical): +1 and +91 numbers
        // with the same digits after it are two people; one without a country code is read as North American. A number two
        // members share keeps the name one of them was given, whichever comes first.
        .groupBy { offer ->
            val digits = offer.number.filter(Char::isDigit)
            when {
                offer.number.trim().startsWith("+") -> "+$digits"
                digits.length == 10 -> "+1$digits"
                digits.length == 11 && digits.startsWith("1") -> "+$digits"
                else -> digits
            }
        }.values.map { same -> same.firstOrNull { it.name != null } ?: same.first() }
