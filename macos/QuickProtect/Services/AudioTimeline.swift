import Foundation

/// Places arriving audio packets on the renderer's clock, in samples.
///
/// Packets are counted rather than timed, which is smooth but only right while
/// every packet is counted and the clock and the camera agree. So a packet that
/// can't be played still takes up its time, and the count is corrected when it
/// has fallen behind the clock or run too far ahead of it. Pure value type, so
/// the rules are tested without an audio device.
struct AudioTimeline {
    private let framesPerPacket: Int64
    /// Distance kept between a packet and the clock, to absorb network jitter.
    let lead: Int64
    /// Beyond this the sound is noticeably later than the picture.
    private let maximumLead: Int64
    /// How long packets may arrive late before the count itself is taken to be
    /// wrong. A burst after a network stall is late too, but passes at once.
    private let lateTolerance: Int64

    private var next: Int64 = 0
    private var lateSince: Int64?

    init(sampleRate: Int64, framesPerPacket: Int64) {
        self.framesPerPacket = framesPerPacket
        lead = sampleRate / 5
        maximumLead = sampleRate
        lateTolerance = sampleRate / 2
    }

    /// Where the next packet belongs, or nil if it must be dropped. `clock` is
    /// the renderer's position, nil until it runs.
    mutating func place(clock: Int64?, rendererReady: Bool) -> Int64? {
        if let clock {
            if next < clock {
                let since = lateSince ?? clock
                lateSince = since
                guard clock - since > lateTolerance else {
                    next += framesPerPacket
                    return nil
                }
                // Packets went missing: start over at a healthy distance.
                next = clock + lead
            } else if next - clock > maximumLead {
                // Dropped without taking up time, which shortens the delay.
                return nil
            }
            lateSince = nil
        }
        let position = next
        next += framesPerPacket
        return rendererReady ? position : nil
    }
}
