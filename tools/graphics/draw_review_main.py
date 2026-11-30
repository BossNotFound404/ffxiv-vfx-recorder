"""Entry point for the offline single-draw reviewer and its optional private replay."""
import sys


if __name__ == "__main__":
    if sys.argv[1:2] == ["frozen-control"]:
        from verify_frozen_packet import main
        del sys.argv[1]
    elif sys.argv[1:2] == ["stencil-review"]:
        from stencil_review import main
        del sys.argv[1]
    elif sys.argv[1:2] == ["conditional-review"]:
        from conditional_review import main
        del sys.argv[1]
    elif sys.argv[1:2] == ["group-sequence"]:
        from pack_group_sequence import main
        del sys.argv[1]
    elif sys.argv[1:2] == ["group-review"]:
        from group_review import main
        del sys.argv[1]
    elif sys.argv[1:2] == ["texture-join"]:
        from packet_texture_join import main
        del sys.argv[1]
    else:
        from draw_pair_transfer import main
    raise SystemExit(main())
