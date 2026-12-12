package com.natvlabs.messagelink.ui.common

import com.natvlabs.messagelink.model.Person

/**
 * A group's avatar as the PC draws one without a picture of its own (ChatAvatar.ArrangeMembers, AvatarComposite): up to four members' faces, each a circle,
 * those without a photo as their initial. Two sit diagonally and larger, overlapping in the middle as Messenger shows them; three put one across the
 * bottom; four fill the quadrants. The list, the conversation's bar, its notification and its shortcut all draw it from here.
 */
object GroupFaces {
    /** One face's place, as fractions of the avatar's side: its centre and its diameter. */
    data class Spot(val x: Float, val y: Float, val diameter: Float)

    /** The members the avatar shows: the first four, each once (a service can list one person twice). */
    fun shown(people: List<Person>): List<Person> = people.distinctBy { it.id }.take(4)

    /** Where each of [count] faces goes; [count] is two to four. The PC's tile is 42 across, its faces 27 (two) or 19 in a 21 quadrant. */
    fun spots(count: Int): List<Spot> {
        if (count <= 2) {
            val d = 27f / 42f
            return listOf(Spot(d / 2, d / 2, d), Spot(1 - d / 2, 1 - d / 2, d))
        }
        val d = 19f / 42f
        return if (count == 3) listOf(Spot(.25f, .25f, d), Spot(.75f, .25f, d), Spot(.5f, .75f, d))
        else listOf(Spot(.25f, .25f, d), Spot(.75f, .25f, d), Spot(.25f, .75f, d), Spot(.75f, .75f, d))
    }

    /**
     * How far the farthest face reaches from the avatar's centre, as a fraction of its side: a circle that shows the whole avatar (a notification's
     * conversation icon, a launcher's mask) has to be this large.
     */
    fun reach(count: Int): Float = spots(count).maxOf { kotlin.math.hypot(it.x - .5f, it.y - .5f) + it.diameter / 2 }
}
