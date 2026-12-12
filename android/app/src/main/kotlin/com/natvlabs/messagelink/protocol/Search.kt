package com.natvlabs.messagelink.protocol

import kotlinx.serialization.Serializable

@Serializable data class SearchRequest(val query: String, val kind: String = "messages", val filters: SearchFilters? = null)
@Serializable data class SearchFilters(val service: String? = null)
@Serializable data class SearchQueryParams(val request: SearchRequest, val cursor: String? = null, val source: String? = null)
@Serializable data class SearchHit(val chat: ChatSummary = ChatSummary(), val message: ChatMessage? = null)
