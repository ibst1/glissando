import Foundation

/// A rectangle in global display coordinates (points, origin at the top left of the main display, y down), as
/// CoreGraphics' CGDisplayBounds gives them.
public struct Rect: Equatable, Codable {
    public var x, y, w, h: Double
    public init(_ x: Double, _ y: Double, _ w: Double, _ h: Double) { self.x = x; self.y = y; self.w = w; self.h = h }
    public var maxX: Double { x + w }
    public var maxY: Double { y + h }
    public func contains(_ px: Double, _ py: Double) -> Bool { px >= x && px < maxX && py >= y && py < maxY }

    public static func union(_ rs: [Rect]) -> Rect {
        guard let f = rs.first else { return Rect(0, 0, 1, 1) }
        var x0 = f.x, y0 = f.y, x1 = f.maxX, y1 = f.maxY
        for r in rs { x0 = min(x0, r.x); y0 = min(y0, r.y); x1 = max(x1, r.maxX); y1 = max(y1, r.maxY) }
        return Rect(x0, y0, x1 - x0, y1 - y0)
    }
}

public struct Display: Equatable {
    public var id: UInt32
    public var bounds: Rect
    public init(id: UInt32, bounds: Rect) { self.id = id; self.bounds = bounds }
}

/// Another Glissando machine placed beside this Mac's screens: which side, and of which display (0 = whichever
/// display has that outer side).
public struct Placed: Codable, Equatable {
    public var id: String        // its hello id (hex), as satellites announce it
    public var name: String
    public var edge: Dir
    public var display: UInt32
    public init(id: String, name: String, edge: Dir, display: UInt32 = 0) {
        self.id = id; self.name = name; self.edge = edge; self.display = display
    }
}

public struct Crossing: Equatable {
    public var id: String
    public var along: Double      // 0...1 along the machine's part of the edge
    public var edge: Dir          // the direction of travel
    public var from: Rect         // the display left
    public var segment: Int, segments: Int
}

public enum Placement {
    /// The pointer at (px, py) moving by (dx, dy) leaves a display through an outer side that has a machine
    /// beside it: that crossing. Several machines at one side share it in equal parts, top to bottom or left to
    /// right, in the order they are placed. As PhoneLink.FindCrossing does on Windows.
    public static func crossing(displays: [Display], placed: [Placed], px: Double, py: Double,
                                dx: Double, dy: Double) -> Crossing? {
        for d in displays {
            let r = d.bounds
            guard r.contains(px, py) else { continue }
            for edge in Dir.allCases {
                let toward: Bool
                switch edge {
                case .left: toward = dx < 0
                case .right: toward = dx > 0
                case .up: toward = dy < 0
                case .down: toward = dy > 0
                }
                guard toward else { continue }
                let onEdge: Bool
                switch edge {
                case .left: onEdge = px <= r.x + 0.5
                case .right: onEdge = px >= r.maxX - 1.5
                case .up: onEdge = py <= r.y + 0.5
                case .down: onEdge = py >= r.maxY - 1.5
                }
                guard onEdge else { continue }
                let (bx, by) = beyond(r, edge, px, py)
                if displays.contains(where: { $0.bounds.contains(bx, by) }) { continue }
                let here = placed.filter { $0.edge == edge && ($0.display == 0 || $0.display == d.id) }
                guard !here.isEmpty else { continue }
                let along = edge.horizontal ? (py - r.y) / max(1, r.h - 1) : (px - r.x) / max(1, r.w - 1)
                let a = min(1, max(0, along))
                let n = here.count
                let part = min(n - 1, Int(a * Double(n)))
                let local = min(1, max(0, a * Double(n) - Double(part)))
                return Crossing(id: here[part].id, along: local, edge: edge, from: r, segment: part, segments: n)
            }
        }
        return nil
    }

    static func beyond(_ r: Rect, _ edge: Dir, _ px: Double, _ py: Double) -> (Double, Double) {
        switch edge {
        case .left: return (r.x - 1, py)
        case .right: return (r.maxX + 0.5, py)
        case .up: return (px, r.y - 1)
        case .down: return (px, r.maxY + 0.5)
        }
    }

    /// Where the pointer coming back lands: on the edge of `from` facing the machine, at `along` of its part.
    public static func returnPoint(from r: Rect, edge: Dir, along: Double, segment: Int = 0, segments: Int = 1) -> (Double, Double) {
        let n = Double(max(1, segments))
        let whole = (Double(segment) + min(1, max(0, along))) / n
        let y = r.y + whole * max(0, r.h - 1)
        let x = r.x + whole * max(0, r.w - 1)
        switch edge {
        case .left: return (r.x + 1, y)
        case .right: return (r.maxX - 2, y)
        case .up: return (x, r.y + 1)
        case .down: return (x, r.maxY - 2)
        }
    }
}
