# ClipHarbor's yt-dlp plugin: videos and GIFs posted inside Reddit comments.
#
# yt-dlp's own Reddit extractor only reads the post, so a comment link gives the post's media (or none).
# Reddit describes media in a comment in two ways. Most comment videos are only a link in the text
# (reddit.com/link/<comment>/video/<id>/player), with the video itself on v.redd.it/<id>. Others, and GIFs, are in
# "media_metadata" as for media embedded in a text post: videos as RedditVideo with HLS/DASH playlists, GIFs
# (Reddit's and Giphy's) as AnimatedImage with an MP4 and a GIF copy. Pictures are left out: ClipHarbor
# downloads videos, audio and GIFs.
#
# ClipHarbor writes this file to yt-dlp-plugins/clipharbor/yt_dlp_plugins/extractor/ next to its own yt-dlp,
# where yt-dlp finds plugins by itself. Sign-in, the session and the error messages come from yt-dlp's
# Reddit extractor, which this builds on.

import json
import re
import urllib.parse

from yt_dlp.extractor.reddit import RedditIE as _RedditBase
from yt_dlp.utils import ExtractorError, int_or_none, traverse_obj, unescapeHTML, url_or_none

__all__ = ['RedditCommentIE']


class RedditCommentIE(_RedditBase):
    IE_NAME = 'reddit:comment'
    IE_DESC = 'Videos and GIFs in Reddit comments (ClipHarbor)'
    # /r/sub/comments/<post>/comment/<comment>/ (new style) or /r/sub/comments/<post>/<title>/<comment>/ (old style)
    _VALID_URL = (r'https?://(?:\w+\.)?reddit(?:media)?\.com/(?P<slug>(?:(?:r|u|user)/[^/]+/)?comments/(?P<id>[^/?#&]+))'
                  r'/(?:comment|[^/?#&]+)/(?P<comment_id>[a-z0-9]+)/?(?:[?#]|$)')
    _TESTS = []

    def _real_extract(self, url):
        slug, post_id, comment_id = self._match_valid_url(url).group('slug', 'id', 'comment_id')
        # One item of a comment with several (each is listed with its own address, so downloading one doesn't
        # fetch them all).
        only = urllib.parse.parse_qs(urllib.parse.urlparse(url).query).get('ch_media', [None])[0]

        # The same session set-up as yt-dlp's Reddit extractor when not signed in.
        if not self._is_logged_in and not self._get_cookies('https://www.reddit.com/').get('loid'):
            self._request_webpage(
                f'https://www.reddit.com/svc/shreddit/{slug}', comment_id,
                'Setting up session via shreddit', 'Session request failed',
                fatal=False, impersonate=True,
                query={'seeker-session': 'false', 'render-mode': 'partial', 'referer': url})

        try:
            data = self._download_json(
                f'https://www.reddit.com/{slug}/comment/{comment_id}/.json', comment_id,
                'Downloading comment JSON', expected_status=403)
        except ExtractorError as e:
            if isinstance(e.cause, json.JSONDecodeError):
                if self._is_logged_in:
                    raise ExtractorError('Your IP address is unable to access the Reddit API', expected=True)
                self.raise_login_required('Account authentication is required')
            raise

        if traverse_obj(data, 'error') == 403:
            reason = data.get('reason')
            if reason == 'quarantined':
                self.raise_login_required('Quarantined subreddit; an account that has opted in is required')
            elif reason == 'private':
                self.raise_login_required('Private subreddit; an account that has been approved is required')
            raise ExtractorError(f'HTTP Error 403 Forbidden; reason given: {reason}')

        post = traverse_obj(data, (0, 'data', 'children', 0, 'data', {dict})) or {}
        comment = next((c for c in traverse_obj(data, (1, 'data', 'children', ..., 'data', {dict}))
                        if c.get('id') == comment_id), None)
        if not comment:
            raise ExtractorError('That comment could not be found; it may have been deleted', expected=True)

        author = comment.get('author')
        info = {
            'title': post.get('title') or f'Comment by {author}',
            'description': comment.get('body'),
            'uploader': author,
            'channel_id': comment.get('subreddit'),
            'timestamp': comment.get('created_utc'),
            'like_count': int_or_none(comment.get('ups')),
            'age_limit': {True: 18, False: 0}.get(post.get('over_18')),
            'webpage_url': f'https://www.reddit.com/{slug}/comment/{comment_id}/',
        }

        # First the list of everything in the comment, then the formats of what's asked for. Counting all of them
        # even when one is asked for (ch_media) keeps its name the same as in the list: "Title (2 of 3)".
        found = []  # (id, kind, media_metadata entry or None)

        # Videos linked in the comment's text (how Reddit's own comment uploads appear).
        text = (comment.get('body') or '') + ' ' + unescapeHTML(comment.get('body_html') or '')
        for m in re.finditer(r'reddit\.com/link/[a-z0-9]+/video/([a-z0-9]+)|v\.redd\.it/([a-z0-9]+)', text):
            vid = m.group(1) or m.group(2)
            if vid not in (f[0] for f in found):
                found.append((vid, 'linked', None))
        for media in traverse_obj(comment, ('media_metadata', ...), expected_type=dict):
            media_id = media.get('id')
            if media_id and media.get('e') in ('RedditVideo', 'AnimatedImage') and media_id not in (f[0] for f in found):
                found.append((media_id, media['e'], media))

        def video_formats(media_id, hls_url, dash_url):
            formats = []
            if hls_url:
                formats.extend(self._extract_m3u8_formats(hls_url, media_id, 'mp4', m3u8_id='hls', fatal=False))
            if dash_url:
                formats.extend(self._extract_mpd_formats(dash_url, media_id, mpd_id='dash', fatal=False))
            return formats

        entries = []
        for n, (media_id, kind, media) in enumerate(found, 1):
            if only and media_id != only:
                continue
            formats = []
            if kind == 'linked':
                formats = video_formats(media_id, f'https://v.redd.it/{media_id}/HLSPlaylist.m3u8',
                                        f'https://v.redd.it/{media_id}/DASHPlaylist.mpd')
            elif kind == 'RedditVideo':
                formats = video_formats(media_id, unescapeHTML(media.get('hlsUrl') or '') or None,
                                        unescapeHTML(media.get('dashUrl') or '') or None)
            else:
                size = media.get('s') or {}
                width, height = int_or_none(size.get('x')), int_or_none(size.get('y'))
                if mp4 := url_or_none(unescapeHTML(size.get('mp4') or '')):
                    formats.append({'format_id': 'mp4', 'url': mp4, 'ext': 'mp4', 'vcodec': 'h264', 'acodec': 'none',
                                    'width': width, 'height': height, 'quality': 1})
                if gif := url_or_none(unescapeHTML(size.get('gif') or '')):
                    formats.append({'format_id': 'gif', 'url': gif, 'ext': 'gif', 'vcodec': 'gif', 'acodec': 'none',
                                    'width': width, 'height': height, 'quality': 0})
            if formats:
                entry = {**info, 'id': media_id.replace('|', '-'), 'display_id': comment_id, 'formats': formats}
                if len(found) > 1:
                    # Each gets its own name, so they don't look alike in the list or save over each other.
                    entry['title'] = f"{info['title']} ({n} of {len(found)})"
                    entry['webpage_url'] = info['webpage_url'] + '?' + urllib.parse.urlencode({'ch_media': media_id})
                entries.append(entry)

        if len(entries) == 1:
            return entries[0]
        if entries:
            return self.playlist_result(entries, comment_id, **info)
        raise ExtractorError('There is no video or GIF in that comment', expected=True)
