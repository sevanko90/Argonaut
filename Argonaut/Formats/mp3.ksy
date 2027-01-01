meta:
  id: mp3
  title: MP3 audio file (MPEG-1/2/2.5 Audio Layer I-III frames, ID3v2 and ID3v1 tags)
  file-extension: mp3
  xref:
    justsolve: MP3
    rfc: 3003
  license: CC0-1.0
  endian: be
  bit-endian: be
doc: |
  An MP3 file is a run of MPEG audio frames, optionally preceded by an
  ID3v2 tag and followed by a 128-byte ID3v1 tag. Each frame starts with
  a 4-byte header whose 11-bit sync word lets a player find frames
  without an index; the header's bitrate, sample rate and padding say
  how long the frame is, so the frames are read one after another.

  The first frame is often not audio: an encoder writes a "Xing" or
  "Info" (or "VBRI") frame holding the frame count and a seek table.
  It is a valid frame and is shown as one.

  ID3v2.2, 2.3 and 2.4 tags are read frame by frame, and text frames
  (T***) are decoded. A tag with the unsynchronisation flag set may
  hold inserted zero bytes that this spec does not remove.

  Not read: APEv2 and Lyrics3 tags. A frame that fails its sync check
  (junk in the stream, a free-format bitrate) ends the frame list with
  an error there.
doc-ref:
  - https://www.mp3-tech.org/programmer/frame_header.html
  - https://id3.org/id3v2.4.0-structure
  - https://id3.org/id3v2.3.0
seq:
  - id: id3v2
    type: id3v2_tag
    if: has_id3v2
  - id: frames
    type: mpeg_frames
    size: audio_end - audio_start
instances:
  id3v2_magic:
    pos: 0
    size: 3
  has_id3v2:
    value: id3v2_magic == [0x49, 0x44, 0x33]
  audio_start:
    value: 'has_id3v2 ? id3v2.len_tag : 0'
  id3v1_magic:
    pos: '_io.size >= 128 ? _io.size - 128 : 0'
    size: 3
  has_id3v1:
    value: _io.size >= 128 and id3v1_magic == [0x54, 0x41, 0x47]
  audio_end:
    value: 'has_id3v1 ? _io.size - 128 : _io.size'
  id3v1:
    pos: _io.size - 128
    type: id3v1_tag
    if: has_id3v1
types:
  mpeg_frames:
    seq:
      - id: before_first_frame
        terminator: 0xff
        include: false
        consume: false
        eos-error: false
        doc: |
          Bytes before the first frame's sync - usually zero padding an
          encoder wrote past the ID3v2 tag's declared size. Empty when the
          audio starts straight after the tag.
      - id: frames
        type: mpeg_frame
        repeat: eos
  mpeg_frame:
    doc-ref: https://www.mp3-tech.org/programmer/frame_header.html
    seq:
      - id: sync
        type: b11
        valid: 0x7ff
      - id: version
        type: b2
        enum: mpeg_version
        valid:
          expr: _ != mpeg_version::reserved
      - id: layer
        type: b2
        enum: layer
        valid:
          expr: _ != layer::reserved
      - id: no_crc
        type: b1
        doc: Set when the frame carries no CRC (the "protection" bit, inverted).
      - id: bitrate_index
        type: b4
        valid:
          min: 1
          max: 14
        doc: |
          Index into the bitrate table for this version and layer.
          0 ("free format") and 15 (invalid) are not read.
      - id: sample_rate_index
        type: b2
        valid:
          max: 2
      - id: padded
        type: b1
        doc: Set when the frame has one extra slot (1 byte; 4 in Layer I).
      - id: private_bit
        type: b1
      - id: channel_mode
        type: b2
        enum: channel_mode
      - id: mode_extension
        type: b2
        doc: Which joint-stereo coding is used, when channel_mode is joint_stereo.
      - id: copyrighted
        type: b1
      - id: original
        type: b1
      - id: emphasis
        type: b2
        enum: emphasis
      - id: crc
        type: u2
        if: not no_crc
      - id: body
        size: len_frame - len_header
    instances:
      len_header:
        value: 'no_crc ? 4 : 6'
      bitrate_kbps:
        value: |
          version == mpeg_version::v1
            ? (layer == layer::layer1
              ? [0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448][bitrate_index]
              : layer == layer::layer2
                ? [0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384][bitrate_index]
                : [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320][bitrate_index])
            : (layer == layer::layer1
              ? [0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256][bitrate_index]
              : [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160][bitrate_index])
      sample_rate:
        value: |
          [44100, 48000, 32000][sample_rate_index]
            / (version == mpeg_version::v1 ? 1 : version == mpeg_version::v2 ? 2 : 4)
        doc: Samples per second.
      samples_per_frame:
        value: |
          layer == layer::layer1 ? 384
            : layer == layer::layer2 or version == mpeg_version::v1 ? 1152
            : 576
      len_frame:
        value: |
          layer == layer::layer1
            ? (12000 * bitrate_kbps / sample_rate + (padded ? 1 : 0)) * 4
            : samples_per_frame / 8 * 1000 * bitrate_kbps / sample_rate + (padded ? 1 : 0)
        doc: The whole frame's length in bytes, header included.
    enums:
      mpeg_version:
        0: v2_5
        1: reserved
        2: v2
        3: v1
      layer:
        0: reserved
        1: layer3
        2: layer2
        3: layer1
      channel_mode:
        0: stereo
        1: joint_stereo
        2: dual_channel
        3: mono
      emphasis:
        0: none
        1: ms_50_15
        2: reserved
        3: ccitt_j17
  id3v2_tag:
    doc-ref: https://id3.org/id3v2.4.0-structure
    seq:
      - id: magic
        contents: ID3
      - id: version_major
        type: u1
        valid:
          min: 2
          max: 4
      - id: version_revision
        type: u1
      - id: unsynchronised
        type: b1
      - id: has_extended_header
        type: b1
        doc: In ID3v2.2 this bit means the tag is compressed instead.
      - id: experimental
        type: b1
      - id: has_footer
        type: b1
        doc: ID3v2.4 only.
      - id: reserved_flags
        type: b4
      - id: len_body
        type: synchsafe_u4
      - id: body
        type: id3v2_body
        size: len_body.value
      - id: footer
        size: 10
        if: version_major == 4 and has_footer
    instances:
      len_tag:
        value: '10 + len_body.value + (version_major == 4 and has_footer ? 10 : 0)'
        doc: The whole tag's length in bytes, header and footer included.
  id3v2_body:
    seq:
      - id: extended_header
        type: id3v2_extended_header
        if: _parent.has_extended_header and _parent.version_major >= 3
      - id: frames
        type: id3v2_frame
        repeat: until
        repeat-until: _.is_padding or _io.eof
        if: not (_parent.has_extended_header and _parent.version_major == 2)
      - id: padding
        size-eos: true
  id3v2_extended_header:
    seq:
      - id: len_raw
        type: u4
        doc: |
          ID3v2.3: a plain size, not counting these 4 bytes.
          ID3v2.4: a synchsafe size counting them.
      - id: rest
        size: 'len_rest'
    instances:
      len_rest:
        value: |
          _parent._parent.version_major == 3
            ? len_raw
            : ((len_raw >> 24 & 0x7f) << 21 | (len_raw >> 16 & 0x7f) << 14 | (len_raw >> 8 & 0x7f) << 7 | (len_raw & 0x7f)) - 4
  id3v2_frame:
    seq:
      - id: raw_id
        size: '_root.id3v2.version_major == 2 ? 3 : 4'
      - id: len_v2_2
        type: b24
        if: not is_padding and _root.id3v2.version_major == 2
      - id: len_raw
        type: u4
        if: not is_padding and _root.id3v2.version_major >= 3
      - id: flags
        type: u2
        if: not is_padding and _root.id3v2.version_major >= 3
      - id: body
        size: len_body
        type:
          switch-on: is_text
          cases:
            true: id3v2_text
        if: not is_padding
    instances:
      is_padding:
        value: raw_id[0] == 0
        doc: The frame list ends where padding (zero bytes) begins.
      frame_id:
        value: raw_id.to_s("ASCII")
        if: not is_padding
      len_body:
        value: |
          _root.id3v2.version_major == 2 ? len_v2_2
            : _root.id3v2.version_major == 4
              ? ((len_raw >> 24 & 0x7f) << 21 | (len_raw >> 16 & 0x7f) << 14 | (len_raw >> 8 & 0x7f) << 7 | (len_raw & 0x7f))
              : len_raw
        if: not is_padding
      is_text:
        value: |
          raw_id[0] == 0x54 and frame_id != "TXX" and frame_id != "TXXX"
            and (_root.id3v2.version_major == 2 or flags & 0x00ff == 0)
        doc: A text frame the spec decodes - not compressed or encrypted.
        if: not is_padding
  id3v2_text:
    seq:
      - id: encoding
        type: u1
        enum: text_encoding
      - id: text
        type:
          switch-on: encoding
          cases:
            text_encoding::latin1: text_latin1
            text_encoding::utf16_bom: text_utf16_bom
            text_encoding::utf16be: text_utf16be
            text_encoding::utf8: text_utf8
    enums:
      text_encoding:
        0: latin1
        1: utf16_bom
        2: utf16be
        3: utf8
  text_latin1:
    seq:
      - id: value
        type: str
        size-eos: true
        terminator: 0
        eos-error: false
        encoding: ISO-8859-1
  text_utf8:
    seq:
      - id: value
        type: str
        size-eos: true
        terminator: 0
        eos-error: false
        encoding: UTF-8
  text_utf16be:
    seq:
      - id: value
        type: str
        size-eos: true
        encoding: UTF-16BE
  text_utf16_bom:
    seq:
      - id: bom
        type: u2
      - id: value
        type:
          switch-on: bom
          cases:
            0xfffe: text_utf16le
            _: text_utf16be
  text_utf16le:
    seq:
      - id: value
        type: str
        size-eos: true
        encoding: UTF-16LE
  synchsafe_u4:
    doc: Four bytes of 7 bits each, high bit clear, so the value never looks like a frame sync.
    seq:
      - id: byte1
        type: u1
      - id: byte2
        type: u1
      - id: byte3
        type: u1
      - id: byte4
        type: u1
    instances:
      value:
        value: (byte1 & 0x7f) << 21 | (byte2 & 0x7f) << 14 | (byte3 & 0x7f) << 7 | (byte4 & 0x7f)
  id3v1_tag:
    doc-ref: https://id3.org/ID3v1
    seq:
      - id: magic
        contents: TAG
      - id: title
        type: str
        size: 30
        terminator: 0
        encoding: ISO-8859-1
      - id: artist
        type: str
        size: 30
        terminator: 0
        encoding: ISO-8859-1
      - id: album
        type: str
        size: 30
        terminator: 0
        encoding: ISO-8859-1
      - id: year
        type: str
        size: 4
        terminator: 0
        encoding: ISO-8859-1
      - id: comment
        type: str
        size: 28
        terminator: 0
        encoding: ISO-8859-1
      - id: comment_tail
        size: 2
        doc: |
          The comment's last two bytes - or, in ID3v1.1, a zero byte and
          the track number.
      - id: genre
        type: u1
        doc: An index into the ID3v1 genre list; 255 means none.
    instances:
      track:
        value: comment_tail[1]
        if: comment_tail[0] == 0 and comment_tail[1] != 0
        doc: ID3v1.1's track number.
